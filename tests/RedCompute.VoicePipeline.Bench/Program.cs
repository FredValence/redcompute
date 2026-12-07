using System.Collections.Concurrent;
using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.PluginSdk;

// Browser bench host. Hosts VoicePipelineProvider DIRECTLY (not RedCompute) with a fake coordinator that delegates to a
// fake Nova (it answers each delegation with one commentary after a short think) and deterministic fake STT and TTS
// (the TTS is a tone, its frequency chosen per session so the page can tell sessions apart).
// Everything listens on 127.0.0.1 only. Options: --port <n>   --udp-ports <begin>-<end>

int httpPort = 18090;
ushort udpBegin = 50200, udpEnd = 50299;
int bargeInMs = 240;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length) httpPort = int.Parse(args[++i]);
    else if (args[i] == "--barge-in-ms" && i + 1 < args.Length) bargeInMs = int.Parse(args[++i]);
    else if (args[i] == "--udp-ports" && i + 1 < args.Length)
    {
        var parts = args[++i].Split('-');
        udpBegin = ushort.Parse(parts[0]); udpEnd = ushort.Parse(parts[1]);
    }
}

var serverLog = new ConcurrentQueue<string>();
void Log(string m) { serverLog.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {m}"); while (serverLog.Count > 400) serverLog.TryDequeue(out _); }
double Now() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds;

var calls = new BenchCalls(Now);
ProviderConfig Config(bool full) => new()
{
    Type = "VoicePipeline",
    Extra = new Dictionary<string, object?>
    {
        ["sttProvider"] = "bench-stt", ["ttsProvider"] = "bench-tts",
        ["silenceMs"] = 500, ["minSpeechMs"] = 300, ["vadHoldMs"] = 120,
        ["waitPhraseDelayMs"] = 60_000, ["novaTimeoutMs"] = 120_000,
        ["fullDuplex"] = full, ["bargeInMs"] = bargeInMs,
        ["udpPortBegin"] = (int)udpBegin, ["udpPortEnd"] = (int)udpEnd, ["maxSessions"] = 4,
    },
};
var providers = new Dictionary<string, VoicePipelineProvider>
{
    ["half"] = new(Config(false), "voice-session", Log, calls),
    ["full"] = new(Config(true), "voice-session", Log, calls),
};
foreach (var p in providers.Values)
{
    p.Trace = (session, mark, at) => { if (Registry.Sessions.TryGetValue(session, out var s)) s.Mark(mark, (at - DateTimeOffset.UnixEpoch).TotalMilliseconds); };
    await p.StartAsync();
}

var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseUrls($"http://127.0.0.1:{httpPort}"); // fixed: there is no option to listen elsewhere
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();

string expectedHost = $"127.0.0.1:{httpPort}";
bool SameOrigin(HttpContext ctx)
{
    if (ctx.Request.Host.Value != expectedHost) return false;
    var origin = ctx.Request.Headers.Origin.ToString();
    return origin.Length == 0 || origin == $"http://{expectedHost}";
}

app.MapGet("/", () => Results.File(Path.Combine(webRoot, "index.html"), "text/html; charset=utf-8"));
app.MapGet("/health", () => Results.Json(new
{
    sessions = providers.Values.Sum(p => p.LiveSessions) / providers.Count, // the count is process-wide: both providers see it
    nativeInitCalls = NativeRuntime.Lifecycle.InitCalls,
    nativeCleanupCalls = NativeRuntime.Lifecycle.CleanupCalls,
    pid = Environment.ProcessId,
}));

app.MapPost("/offer", async (HttpContext ctx) =>
{
    if (!SameOrigin(ctx)) return Results.StatusCode(403);
    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = doc.RootElement;
    var offer = root.GetProperty("offerSdp").GetString()!;
    var mode = root.TryGetProperty("mode", out var m) ? m.GetString()! : "half";
    var tone = root.TryGetProperty("tone", out var t) ? t.GetDouble() : 660;
    var reply = root.TryGetProperty("reply", out var r) ? r.GetString()! : "short";
    var provider = providers[mode];
    var auth = new BenchAuth();
    calls.Tones[auth] = tone;
    var session = new BenchSession(Now) { Provider = provider, Reply = reply };
    try
    {
        var created = await provider.CreateVoiceSessionAsync(
            new VoiceSessionCreateRequest("bench", offer, "pipeline", "bench-tts/Serena", "", null!) { CallAuthorization = auth },
            session.OnEvent, CancellationToken.None);
        session.ProviderSessionId = created.ProviderSessionId;
        Registry.Sessions[created.ProviderSessionId] = session;
        return Results.Json(new { id = created.ProviderSessionId, answerSdp = created.AnswerSdp });
    }
    catch (Exception ex)
    {
        Log($"/offer failed: {ex.GetType().Name}");
        return Results.Json(new { error = ex.Message }, statusCode: ex is VoicePipelineBusyException ? 503 : 500);
    }
});

app.MapGet("/trace/{id}", (string id) => Registry.Sessions.TryGetValue(id, out var s) ? Results.Json(s.Snapshot()) : Results.NotFound());
app.MapPost("/close/{id}", async (HttpContext ctx, string id) =>
{
    if (!SameOrigin(ctx)) return Results.StatusCode(403);
    if (!Registry.Sessions.TryGetValue(id, out var s)) return Results.NotFound();
    await s.Provider.CloseVoiceSessionAsync(id, CancellationToken.None);
    return Results.NoContent();
});
app.MapGet("/log", () => Results.Json(serverLog.ToArray()));

app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"LISTENING http://127.0.0.1:{httpPort} udp {udpBegin}-{udpEnd}"));
app.Run();


internal static class Registry { public static readonly ConcurrentDictionary<string, BenchSession> Sessions = new(); }

internal sealed class BenchAuth : VoiceCallAuthorization { }

/// <summary>The fake coordinator's view of one session: its events and the provider's marks, with epoch milliseconds.</summary>
internal sealed class BenchSession(Func<double> now)
{
    private readonly object _lock = new();
    private readonly List<object> _events = new();
    private readonly List<object> _marks = new();
    private int _closed;
    public required VoicePipelineProvider Provider { get; init; }
    public string ProviderSessionId { get; set; } = "";
    public required string Reply { get; init; }

    public void Mark(string name, double at) { lock (_lock) _marks.Add(new { name, at }); }

    public Task OnEvent(VoiceProviderEvent e)
    {
        lock (_lock)
        {
            _events.Add(new { at = now(), e.Type, e.EventId, e.Delta, e.DelegationId, e.ErrorCode });
            if (e.Type == "session.closed") _closed++;
        }
        if (e.Type == "session.delegation.created" && e.DelegationId is { } id)
        {
            // Nova: it thinks for 300 ms, then answers with one commentary. Never awaited by the provider's pump.
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                Mark("nova_reply_sent", now());
                var text = Reply == "long" ? "Voici une réponse assez longue que Nova dit à voix haute." : "Voici la réponse de Nova.";
                try { await Provider.SendDelegationUpdateAsync(ProviderSessionId, id, new VoiceDelegationUpdate($"nova-{Guid.NewGuid():N}", "commentary", text), CancellationToken.None); }
                catch (KeyNotFoundException) { }
            });
        }
        return Task.CompletedTask;
    }

    public object Snapshot()
    {
        lock (_lock) return new { events = _events.ToArray(), marks = _marks.ToArray(), closedEvents = _closed, metrics = Provider.MetricsOf(ProviderSessionId) };
    }
}

/// <summary>Fake STT and TTS. The TTS is a tone (its frequency per session), delivered after a first-byte delay.</summary>
internal sealed class BenchCalls(Func<double> now) : IVoiceCapabilityCalls
{
    public ConcurrentDictionary<VoiceCallAuthorization, double> Tones { get; } = new();

    public Task<EphemeralResult> InvokeEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new { text = "Bonjour Nova", segments = new[] { new { text = "Bonjour Nova", no_speech_prob = 0.02 } } });
        return Task.FromResult(new EphemeralResult { ContentType = "application/json", Data = json });
    }

    public async Task<EphemeralStream> InvokeEphemeralStreamAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        var text = (string)invocation.Parameters["text"]!;
        double hz = Tones.TryGetValue(invocation.Authorization, out var f) ? f : 660;
        int ms = text.Contains("longue") ? 6000 : 1500;
        await Task.Delay(120, ct); // first byte of the synthesis
        var pcm = new short[24000 * ms / 1000];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * hz * i / 24000) * 9000);
        return new EphemeralStream { ContentType = "audio/wav", Body = new MemoryStream(Wav.Encode(pcm, 24000)) };
    }
}
