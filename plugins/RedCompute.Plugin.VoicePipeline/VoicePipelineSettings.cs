using System.Text.Json;
using RedCompute.Core.Configuration;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>
/// The provider's settings, read from the extra keys of its entry in the voice-session capability's provider list
/// (<c>ProviderConfig.Extra</c>, names case-insensitive). The speech providers have no default: the pipeline names
/// them and fails rather than fall back to another one (the active provider of stt or tts could be a cloud service).
/// </summary>
internal sealed record VoicePipelineSettings
{
    public string SttProvider { get; init; } = "";
    public string TtsProvider { get; init; } = "";
    /// <summary>
    /// More TTS providers a voice key may name (an allow list). The client's voice key is data from the browser side: it never
    /// picks a provider outside <see cref="TtsProvider"/> and this list.
    /// </summary>
    public IReadOnlyList<string> TtsProviders { get; init; } = [];
    public bool AllowsTtsProvider(string name) => string.Equals(name, TtsProvider, StringComparison.Ordinal) || TtsProviders.Contains(name, StringComparer.Ordinal);
    /// <summary>Language of the conversation, a code of the STT (<c>fr</c>).</summary>
    public string Language { get; init; } = "fr";

    // Turn detection
    public double VadThresholdDbfs { get; init; } = -45;
    public int VadHoldMs { get; init; } = 120;
    public int SilenceMs { get; init; } = 700;
    public int MinSpeechMs { get; init; } = 300;
    public int MaxTurnMs { get; init; } = 30_000;

    // Speaking
    /// <summary>
    /// Barge-in needs the browser to cancel the echo of the speaker. Without it (the default), the provider is
    /// half-duplex: it ignores the microphone while it speaks, so it never hears itself and answers itself.
    /// </summary>
    public bool FullDuplex { get; init; }
    public int BargeInMs { get; init; } = 240;
    public int HalfDuplexTailMs { get; init; } = 400;
    public int WaitPhraseDelayMs { get; init; } = 6_000;
    public string WaitPhrase { get; init; } = Text.Phrases.Wait;
    /// <summary>How long Nova may stay silent before the provider says so. The coordinator closes a session idle for 60 s.</summary>
    public int NovaTimeoutMs { get; init; } = 45_000;
    public int MaxDelegationsPerMinute { get; init; } = 6;

    // Resources
    public int MaxSessions { get; init; } = 4;
    public ushort UdpPortBegin { get; init; } = 50100;
    public ushort UdpPortEnd { get; init; } = 50199;
    public int MaxSessionMinutes { get; init; } = 20;
    public int ConnectTimeoutMs { get; init; } = 20_000;
    public int SttTimeoutMs { get; init; } = 30_000;
    public int FatalFailureStreak { get; init; } = 3;

    private static readonly Dictionary<string, string> TtsLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fr"] = "French", ["en"] = "English", ["zh"] = "Chinese", ["ja"] = "Japanese", ["ko"] = "Korean",
    };

    /// <summary>The TTS names its languages in English words ("French"); the STT takes a code ("fr").</summary>
    public string TtsLanguage => TtsLanguages.TryGetValue(Language, out var name) ? name : throw new InvalidOperationException(
        $"language '{Language}' is not supported by the local TTS");

    public static VoicePipelineSettings From(ProviderConfig config)
    {
        var extra = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (config.Extra is not null) foreach (var (key, value) in config.Extra) extra[key] = value;
        var d = new VoicePipelineSettings();
        return d with
        {
            SttProvider = Str(extra, "sttProvider", d.SttProvider),
            TtsProvider = Str(extra, "ttsProvider", d.TtsProvider),
            TtsProviders = List(extra, "ttsProviders"),
            Language = Str(extra, "language", d.Language),
            VadThresholdDbfs = Dbl(extra, "vadThresholdDbfs", d.VadThresholdDbfs),
            VadHoldMs = Int(extra, "vadHoldMs", d.VadHoldMs, 0, 1000),
            SilenceMs = Int(extra, "silenceMs", d.SilenceMs, 100, 5000),
            MinSpeechMs = Int(extra, "minSpeechMs", d.MinSpeechMs, 40, 5000),
            MaxTurnMs = Int(extra, "maxTurnMs", d.MaxTurnMs, 1000, 120_000),
            FullDuplex = Bool(extra, "fullDuplex", d.FullDuplex),
            BargeInMs = Int(extra, "bargeInMs", d.BargeInMs, 40, 2000),
            HalfDuplexTailMs = Int(extra, "halfDuplexTailMs", d.HalfDuplexTailMs, 0, 3000),
            WaitPhraseDelayMs = Int(extra, "waitPhraseDelayMs", d.WaitPhraseDelayMs, 0, 60_000),
            WaitPhrase = Str(extra, "waitPhrase", d.WaitPhrase),
            NovaTimeoutMs = Int(extra, "novaTimeoutMs", d.NovaTimeoutMs, 1000, 600_000),
            MaxDelegationsPerMinute = Int(extra, "maxDelegationsPerMinute", d.MaxDelegationsPerMinute, 1, 60),
            MaxSessions = Int(extra, "maxSessions", d.MaxSessions, 1, 16),
            UdpPortBegin = (ushort)Int(extra, "udpPortBegin", d.UdpPortBegin, 1024, 65535),
            UdpPortEnd = (ushort)Int(extra, "udpPortEnd", d.UdpPortEnd, 1024, 65535),
            MaxSessionMinutes = Int(extra, "maxSessionMinutes", d.MaxSessionMinutes, 1, 120),
            ConnectTimeoutMs = Int(extra, "connectTimeoutMs", d.ConnectTimeoutMs, 100, 120_000),
            FatalFailureStreak = Int(extra, "fatalFailureStreak", d.FatalFailureStreak, 1, 20),
        };
    }

    /// <summary>Why this configuration cannot open a session, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(SttProvider)) return "the setting sttProvider (the speech-to-text provider, named exactly) is missing";
        if (string.IsNullOrWhiteSpace(TtsProvider)) return "the setting ttsProvider (the text-to-speech provider, named exactly) is missing";
        if (UdpPortEnd < UdpPortBegin) return "udpPortEnd is below udpPortBegin";
        if (!TtsLanguages.ContainsKey(Language)) return $"the language '{Language}' is not supported by the local TTS";
        return null;
    }

    private static string Str(Dictionary<string, object?> extra, string key, string fallback)
        => extra.TryGetValue(key, out var v) && AsText(v) is { Length: > 0 } s ? s : fallback;

    private static IReadOnlyList<string> List(Dictionary<string, object?> extra, string key)
    {
        if (!extra.TryGetValue(key, out var v)) return [];
        return v switch
        {
            string s => s.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            JsonElement { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToArray(),
            IEnumerable<string> list => list.Select(x => x.Trim()).Where(x => x.Length > 0).ToArray(),
            _ => [],
        };
    }

    private static string? AsText(object? v) => v switch
    {
        string s => s.Trim(),
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()?.Trim(),
        _ => null,
    };

    private static double Dbl(Dictionary<string, object?> extra, string key, double fallback)
    {
        if (!extra.TryGetValue(key, out var v)) return fallback;
        return v switch
        {
            double d => d,
            int i => i,
            long l => l,
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            string s when double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
            _ => fallback,
        };
    }

    private static int Int(Dictionary<string, object?> extra, string key, int fallback, int min, int max)
        => (int)Math.Clamp(Math.Round(Dbl(extra, key, fallback)), min, max);

    private static bool Bool(Dictionary<string, object?> extra, string key, bool fallback)
    {
        if (!extra.TryGetValue(key, out var v)) return fallback;
        return v switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            string s when bool.TryParse(s, out var b) => b,
            _ => fallback,
        };
    }
}
