using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Core.Providers;
using RedCompute.Plugin.LocalWsl;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// What of a local backend's own output reaches RedCompute's log. The local TTS server logs an excerpt of the text it
/// speaks, so for the voice capabilities only the fact that a warning or an error was printed is relayed once the
/// backend runs; the start-up lines, from which a backend that fails to start is diagnosed, are relayed in full.
/// </summary>
public sealed class BackendLogRelayTests
{
    private const string SpokenText = "CANARY-SPOKEN-TEXT-2d7e41b9-never-logged";
    private const string StartupLine = "Loading model checkpoint /models/qwen3-tts";

    [Fact]
    public async Task A_voice_backend_relays_its_startup_lines_then_only_that_a_warning_or_error_happened()
    {
        var log = await RunAsync("tts", settings: null);

        Assert.Contains($"[Backend] {StartupLine}", log.Startup);
        Assert.Contains("[Backend:err] Traceback while loading", log.Startup);
        // After start: the line with the text is dropped, a warning and an error are reported without their text.
        Assert.Equal(
            [
                $"[Backend] WARNING line withheld ({WarningLine.Length} characters)",
                $"[Backend:err] ERROR line withheld ({ErrorLine.Length} characters)",
                $"[Backend] ERROR line withheld ({TimestampedError.Length} characters)",
            ],
            log.AfterStart);
        Assert.DoesNotContain(log.All, line => line.Contains(SpokenText));
        Assert.DoesNotContain(log.All, line => line.Contains("CANARY"));
    }

    [Fact]
    public async Task The_same_applies_to_stt()
    {
        var log = await RunAsync("stt", settings: null);

        Assert.Equal(3, log.AfterStart.Count);
        Assert.DoesNotContain(log.AfterStart, line => line.Contains(SpokenText));
    }

    [Fact]
    public async Task Other_providers_keep_relaying_every_line()
    {
        var log = await RunAsync("image-gen", settings: null);

        Assert.Contains($"[Backend] {InfoLine}", log.AfterStart);
        Assert.Contains($"[Backend] {WarningLine}", log.AfterStart);
        Assert.Contains($"[Backend:err] {ErrorLine}", log.AfterStart);
    }

    [Fact]
    public async Task The_provider_setting_overrides_the_default()
    {
        var all = await RunAsync("tts", settings: "all");
        var none = await RunAsync("tts", settings: "none");

        Assert.Contains($"[Backend] {InfoLine}", all.AfterStart);
        Assert.Empty(none.AfterStart);
        // Starting up is diagnosed from the log whatever the setting.
        Assert.Contains($"[Backend] {StartupLine}", none.Startup);
    }

    [Theory]
    [InlineData("WARNING: slow", "WARNING")]
    [InlineData("warning: slow", "WARNING")]
    [InlineData("WARN slow", "WARNING")]
    [InlineData("[ERROR] boom", "ERROR")]
    [InlineData("ERROR:    boom", "ERROR")]
    [InlineData("CRITICAL - boom", "CRITICAL")]
    [InlineData("2026-12-06 10:00:00,123 ERROR boom", "ERROR")]
    [InlineData("2026-12-06T10:00:00Z WARNING boom", "WARNING")]
    public void Lines_that_start_with_a_level_are_reported_by_level_and_length(string line, string level)
        => Assert.Equal($"[Backend] {level} line withheld ({line.Length} characters)",
            BackendLogRelay.Relay("warnings", startingUp: false, "Backend", line));

    [Theory]
    [InlineData("INFO: synthesizing text")]
    [InlineData("INFO:     127.0.0.1:50000 - \"POST /synthesize/wav HTTP/1.1\" 200 OK")]
    [InlineData("synthesizing: the user said an error occurred in the warning system")]
    [InlineData("")]
    [InlineData("   ")]
    public void Other_lines_are_dropped(string line)
        => Assert.Null(BackendLogRelay.Relay("warnings", startingUp: false, "Backend", line));

    [Fact]
    public async Task Output_flushed_while_the_backend_is_stopped_is_filtered_like_the_rest()
    {
        // A Python server started without -u keeps its stdout in a buffer, which it writes when it exits: while the
        // provider is Draining. That is what it served, and it must not reach the log in full.
        var log = await RunAsync("tts", settings: null, flushedOnExit: "synthesizing: " + SpokenText + " buffered until exit");

        Assert.DoesNotContain(log.All, line => line.Contains(SpokenText));
        Assert.Contains(log.Stopping, line => line.StartsWith("[Backend]") || line.StartsWith("[LocalWsl]"));
    }

    [Fact]
    public async Task A_warning_flushed_while_the_backend_is_stopped_is_reported_without_its_text()
    {
        var line = "WARNING: last request for '" + SpokenText + "'";
        var log = await RunAsync("tts", settings: null, flushedOnExit: line);

        Assert.Contains($"[Backend] WARNING line withheld ({line.Length} characters)", log.Stopping);
        Assert.DoesNotContain(log.All, l => l.Contains(SpokenText));
    }

    [Fact]
    public void Only_while_starting_is_every_line_relayed_in_any_mode()
    {
        Assert.Equal("[Backend] anything", BackendLogRelay.Relay("warnings", startingUp: true, "Backend", "anything"));
        Assert.Equal("[Backend] anything", BackendLogRelay.Relay("none", startingUp: true, "Backend", "anything"));
    }

    [Theory]
    [InlineData("tts", null, "warnings")]
    [InlineData("stt", null, "warnings")]
    [InlineData("image-gen", null, "all")]
    [InlineData("tts", "all", "all")]
    [InlineData("tts", " NONE ", "none")]
    [InlineData("image-gen", "warnings", "warnings")]
    [InlineData("tts", "verbose", "warnings")]
    public void Mode_is_the_setting_when_it_is_valid_and_else_the_capabilitys_default(string slug, string? setting, string expected)
        => Assert.Equal(expected, BackendLogRelay.ModeFor(Config(0, setting), slug));

    // ---- through the provider ----------------------------------------------------------------------------

    private const string InfoLine = "INFO: synthesizing text='" + SpokenText + "'";
    private const string WarningLine = "WARNING: voice not loaded for text '" + SpokenText + "'";
    private const string ErrorLine = "ERROR: synthesis failed for '" + SpokenText + "'";
    private const string TimestampedError = "2026-12-06 10:00:00,123 ERROR tts.server: failed '" + SpokenText + "'";

    private sealed record Captured(List<string> Startup, List<string> AfterStart, List<string> Stopping)
    {
        public IEnumerable<string> All => Startup.Concat(AfterStart).Concat(Stopping);
    }

    /// <summary>Starts a LocalWsl provider over a fake process and a fake health endpoint, then lets the backend print.</summary>
    private static async Task<Captured> RunAsync(string slug, string? settings, string? flushedOnExit = null)
    {
        await using var backend = await FakeBackend.StartAsync();
        var healthy = false;
        backend.Handler = ctx =>
        {
            ctx.Response.StatusCode = healthy ? 200 : 503;
            return Task.CompletedTask;
        };
        var port = new Uri(backend.Url).Port;
        var lines = new List<string>();
        var process = new FakeBackendProcess(() => healthy = true) { LineOnKill = flushedOnExit };
        var provider = new LocalWslProvider(Config(port, settings), slug, line => { lock (lines) lines.Add(line); })
        {
            LaunchServerProcess = _ => process,
        };

        Assert.True(await provider.StartAsync());
        int started;
        lock (lines) started = lines.Count;
        process.EmitOut(InfoLine);
        process.EmitOut(WarningLine);
        process.EmitErr(ErrorLine);
        process.EmitOut(TimestampedError);
        int running;
        lock (lines) running = lines.Count;
        await provider.StopAsync();

        lock (lines)
        {
            var afterStart = lines.Skip(started).Take(running - started).Where(l => l.StartsWith("[Backend")).ToList();
            return new Captured([.. lines.Take(started)], afterStart, [.. lines.Skip(running)]);
        }
    }

    private static ProviderConfig Config(int port, string? setting) => new()
    {
        Type = "LocalWsl",
        ServerPath = Path.Combine(Path.GetTempPath(), "relay-test-server"),
        BackendPort = port,
        StartupTimeoutSeconds = 20,
        Extra = setting is null ? null : new Dictionary<string, object?> { ["backendLogRelay"] = JsonSerializer.SerializeToElement(setting) },
    };

    /// <summary>A backend process that prints a start-up banner and, once it has, answers its health check.</summary>
    private sealed class FakeBackendProcess(Action becomeHealthy) : IHostProcess
    {
        public event Action<string?>? OutputLine;
        public event Action<string?>? ErrorLine;
        public event EventHandler? Exited { add { } remove { } }

        public void EmitOut(string line) => OutputLine?.Invoke(line);
        public void EmitErr(string line) => ErrorLine?.Invoke(line);

        public void BeginOutputReadLine() => OutputLine?.Invoke(StartupLine);
        public void BeginErrorReadLine()
        {
            ErrorLine?.Invoke("Traceback while loading");
            becomeHealthy();
        }

        public string NodeId => "node-test";
        public int Id => 4242;
        public DateTime StartTimeUtc => DateTime.UtcNow;
        public long CreatedUtcTicks => DateTime.UtcNow.Ticks;
        public StreamWriter StandardInput => throw new NotSupportedException();
        public StreamReader StandardOutput => throw new NotSupportedException();
        public StreamReader StandardError => throw new NotSupportedException();
        public bool EnableRaisingEvents { get; set; }
        public bool HasExited => false;
        public int ExitCode => 0;
        /// <summary>What the process prints when it is killed: its buffered output, written as it exits.</summary>
        public string? LineOnKill { get; init; }
        public void Kill(bool entireProcessTree)
        {
            if (LineOnKill is { } line) OutputLine?.Invoke(line);
        }
        public bool WaitForExit(int milliseconds) => true;
        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
