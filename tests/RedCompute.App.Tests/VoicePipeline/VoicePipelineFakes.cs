using System.Text;
using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.PluginSdk;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>A transport with no network: the test feeds the user's audio frames and watches what the provider plays and sends.</summary>
internal sealed class FakePeer : IVoicePeer, IDisposable
{
    private readonly List<string> _sent = new();
    private readonly CancellationTokenSource _stop = new();
    private int _disposeCount;

    public FakePeer(TimeSpan? frameInterval = null)
    {
        // The playback is consumed fast (1 ms per 20 ms frame) unless a test wants it in real time.
        var interval = frameInterval ?? TimeSpan.FromMilliseconds(1);
        _ = Task.Run(async () =>
        {
            var frame = new short[PlaybackBuffer.FrameSamples];
            while (!_stop.IsCancellationRequested)
            {
                if (Playback.Take(frame)) Interlocked.Add(ref _framesPlayed, 1);
                try { await Task.Delay(interval, _stop.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    private long _framesPlayed;
    public long FramesPlayed => Interlocked.Read(ref _framesPlayed);
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public PlaybackBuffer Playback { get; } = new();
    public Action<short[]>? OnAudioFrame { get; set; }
    public Action? OnOpened { get; set; }
    public Action<string>? OnFailed { get; set; }
    public int DisposeCount => Volatile.Read(ref _disposeCount);
    public Func<string, Task<string>>? Negotiate { get; set; }
    public bool OpenOnNegotiate { get; set; } = true;

    public async Task<string> NegotiateAsync(string offerSdp, CancellationToken ct)
    {
        var answer = Negotiate is null ? "answer-sdp" : await Negotiate(offerSdp);
        if (OpenOnNegotiate) _ = Task.Run(async () => { await Task.Delay(5); OnOpened?.Invoke(); });
        return answer;
    }

    public bool SendText(string json) { lock (_sent) _sent.Add(json); return true; }
    public string[] Sent { get { lock (_sent) return _sent.ToArray(); } }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCount);
        _stop.Cancel();
    }

    /// <summary>Frames of a tone loud enough to be voice (about -20 dBFS) or of silence, 20 ms each.</summary>
    public void Voice(int ms, short amplitude = 6000) => Feed(ms, amplitude);
    public void Silence(int ms) => Feed(ms, 0);

    private double _phase;
    private void Feed(int ms, short amplitude)
    {
        for (int f = 0; f < ms / 20; f++)
        {
            var frame = new short[TurnDetector.FrameSamples];
            if (amplitude != 0)
                for (int i = 0; i < frame.Length; i++) { frame[i] = (short)(Math.Sin(_phase) * amplitude); _phase += 2 * Math.PI * 300 / 16000; }
            OnAudioFrame?.Invoke(frame);
            if (f % 20 == 19) Thread.Sleep(2); // do not outrun the pipeline's bounded input queue
        }
    }
}

internal sealed class FakeAuthorization : VoiceCallAuthorization { }

/// <summary>Fake STT and TTS. Records the calls (the texts are the test's own, never real content).</summary>
internal sealed class FakeCalls : IVoiceCapabilityCalls
{
    private readonly object _lock = new();
    public List<EphemeralInvocation> SttCalls { get; } = new();
    public List<EphemeralInvocation> TtsCalls { get; } = new();
    public int TtsCancelled;

    public Func<EphemeralInvocation, string>? SttText { get; set; }
    public string SttDefaultText { get; set; } = "Bonjour Nova";
    public string? SttError { get; set; }
    public string? TtsError { get; set; }
    public bool SttThrows { get; set; }
    public bool TtsThrows { get; set; }
    public int TtsDurationMs { get; set; } = 200;
    public TimeSpan TtsFirstByteDelay { get; set; }
    /// <summary>When set, the synthesis of every sentence waits for it (a slow synthesis), then answers.</summary>
    public Task? TtsGate { get; set; }
    public Func<EphemeralInvocation, Stream?>? TtsBody { get; set; }

    public string[] SpokenTexts { get { lock (_lock) return TtsCalls.Select(c => (string)c.Parameters["text"]!).ToArray(); } }

    public Task<EphemeralResult> InvokeEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        lock (_lock) SttCalls.Add(invocation);
        if (SttThrows) throw new InvalidOperationException("simulated STT crash");
        if (SttError != null) return Task.FromResult(new EphemeralResult { ErrorCode = SttError });
        var text = SttText?.Invoke(invocation) ?? SttDefaultText;
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            text,
            segments = new[] { new { text, no_speech_prob = 0.05 } },
        });
        return Task.FromResult(new EphemeralResult { ContentType = "application/json", Data = json });
    }

    public async Task<EphemeralStream> InvokeEphemeralStreamAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        lock (_lock) TtsCalls.Add(invocation);
        if (TtsThrows) throw new InvalidOperationException("simulated TTS crash");
        if (TtsError != null) return new EphemeralStream { ErrorCode = TtsError };
        if (TtsFirstByteDelay > TimeSpan.Zero) await Task.Delay(TtsFirstByteDelay, ct);
        var gate = TtsGate;
        var body = TtsBody?.Invoke(invocation) ?? new MemoryStream(ToneWav(TtsDurationMs, 24000));
        return new EphemeralStream
        {
            ContentType = "audio/wav",
            Body = new GatedStream(body, gate, ct, () => Interlocked.Increment(ref TtsCancelled)),
        };
    }

    public static byte[] ToneWav(int ms, int rate)
    {
        var pcm = new short[rate * ms / 1000];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000);
        return Wav.Encode(pcm, rate);
    }

    /// <summary>A body that waits for a gate before the first byte, and counts a disposal before its end as a cancellation.</summary>
    private sealed class GatedStream(Stream inner, Task? gate, CancellationToken ct, Action onCancelled) : Stream
    {
        private bool _ended, _disposed;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (gate != null) await gate.WaitAsync(cancellationToken);
            int n = await inner.ReadAsync(buffer, cancellationToken);
            if (n == 0) _ended = true;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (!_ended) onCancelled();
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>What the coordinator would receive: the provider's events, in order.</summary>
internal sealed class EventLog
{
    private readonly List<VoiceProviderEvent> _events = new();
    public Func<VoiceProviderEvent, Task>? Behind { get; set; }

    public Func<VoiceProviderEvent, Task> Sink => async evt =>
    {
        lock (_events) _events.Add(evt);
        if (Behind != null) await Behind(evt);
    };

    public VoiceProviderEvent[] All { get { lock (_events) return _events.ToArray(); } }
    public string[] Types => All.Select(e => e.Type).ToArray();
    public VoiceProviderEvent[] Of(string type) => All.Where(e => e.Type == type).ToArray();

    public async Task<VoiceProviderEvent> WaitAsync(Func<VoiceProviderEvent, bool> predicate, int timeoutMs = 5000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var hit = All.FirstOrDefault(predicate);
            if (hit != null) return hit;
            await Task.Delay(5);
        }
        throw new TimeoutException("event not seen; got: " + string.Join(", ", Types));
    }

    public Task<VoiceProviderEvent> WaitForType(string type, int timeoutMs = 5000) => WaitAsync(e => e.Type == type, timeoutMs);
}

internal static class VoicePipelineTestKit
{
    /// <summary>A provider with its own session slots: the limit is process-wide in production, a test must not depend on another one's leftovers.</summary>
    public static VoicePipelineProvider NewProvider(ProviderConfig config, Action<string> log, IVoiceCapabilityCalls? calls,
        Func<VoicePipelineSettings, IVoicePeer> peerFactory)
        => new(config, log, calls, peerFactory, new SessionSlots());

    public static ProviderConfig Config(Action<Dictionary<string, object?>>? tweak = null)
    {
        var extra = new Dictionary<string, object?>
        {
            ["sttProvider"] = "stt-test",
            ["ttsProvider"] = "tts-test",
            ["silenceMs"] = 100,
            ["vadHoldMs"] = 40,
            ["minSpeechMs"] = 60,
            ["waitPhraseDelayMs"] = 60_000,   // off unless a test asks
            ["novaTimeoutMs"] = 120_000,
            ["halfDuplexTailMs"] = 0,
        };
        tweak?.Invoke(extra);
        return new ProviderConfig { Type = "VoicePipeline", Extra = extra };
    }

    public static VoiceSessionCreateRequest Request(string voice = "tts-test/Serena", string offer = "offer-sdp")
        => new("vs_test", offer, "pipeline", voice, "Be Nova.", null!) { CallAuthorization = new FakeAuthorization() };

    public static async Task<(VoicePipelineProvider Provider, string SessionId)> OpenAsync(FakeCalls calls, FakePeer peer, EventLog log,
        Action<Dictionary<string, object?>>? tweak = null, string voice = "tts-test/Serena")
    {
        var provider = VoicePipelineTestKit.NewProvider(Config(tweak), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request(voice), log.Sink, CancellationToken.None);
        await log.WaitForType("session.started");
        return (provider, created.ProviderSessionId);
    }

    /// <summary>One user turn: voice, then enough silence to end it.</summary>
    public static void Say(this FakePeer peer, int voiceMs = 300, int silenceMs = 400)
    {
        peer.Voice(voiceMs);
        peer.Silence(silenceMs);
    }

    public static VoiceDelegationUpdate Update(string eventId, string kind, string content) => new(eventId, kind, content);

    public static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }
}
