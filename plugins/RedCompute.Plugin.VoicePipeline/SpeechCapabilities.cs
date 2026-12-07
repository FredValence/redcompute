using System.Text.Json;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>What a call of the speech capabilities gave: the content, or a stable code (never a message of the call).</summary>
internal sealed record SttOutcome(IReadOnlyList<(string? Text, double NoSpeechProb)>? Segments, string? ErrorCode)
{
    public bool Ok => ErrorCode is null;
}

/// <summary>
/// The pipeline's side of <see cref="IVoiceCapabilityCalls"/>, for one voice session: speech to text and text to
/// speech with the session's authorization, with each provider named exactly (there is no fallback to the active
/// provider of the capability, which could be a cloud service).
/// </summary>
internal sealed class SpeechCapabilities
{
    private readonly IVoiceCapabilityCalls _calls;
    private readonly VoiceCallAuthorization _authorization;
    private readonly VoicePipelineSettings _settings;
    private readonly string _ttsProvider, _voice;

    public SpeechCapabilities(IVoiceCapabilityCalls calls, VoiceCallAuthorization authorization,
        VoicePipelineSettings settings, string ttsProvider, string voice)
    {
        _calls = calls;
        _authorization = authorization;
        _settings = settings;
        _ttsProvider = ttsProvider;
        _voice = voice;
    }

    public async Task<SttOutcome> TranscribeAsync(short[] pcm16k, CancellationToken ct)
    {
        var wav = Wav.Encode(pcm16k, TurnDetector.SampleRate);
        var invocation = new EphemeralInvocation
        {
            CapabilitySlug = "stt",
            ProviderName = _settings.SttProvider,
            Authorization = _authorization,
            Parameters = new Dictionary<string, object?>
            {
                ["audio_base64"] = Convert.ToBase64String(wav),
                ["language"] = _settings.Language,
                ["vad_filter"] = true,
            },
        };
        EphemeralResult result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_settings.SttTimeoutMs);
            result = await _calls.InvokeEphemeralAsync(invocation, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(null, "stt_timeout"); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, EphemeralErrorCodes.InternalError); }
        if (!result.Success) return new(null, result.ErrorCode);
        try
        {
            using var doc = JsonDocument.Parse(result.Data);
            var segments = new List<(string?, double)>();
            if (doc.RootElement.TryGetProperty("segments", out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var s in array.EnumerateArray())
                    segments.Add((s.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                        s.TryGetProperty("no_speech_prob", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0));
            else if (doc.RootElement.TryGetProperty("text", out var whole) && whole.ValueKind == JsonValueKind.String)
                segments.Add((whole.GetString(), 0));
            return new(segments, null);
        }
        catch (JsonException) { return new(null, "stt_bad_response"); }
    }

    /// <summary>Opens the streamed synthesis of one sentence. The caller reads and disposes the stream (disposing cuts the call).</summary>
    public async Task<EphemeralStream> OpenSpeechAsync(string text, CancellationToken ct)
    {
        var invocation = new EphemeralInvocation
        {
            CapabilitySlug = "tts",
            ProviderName = _ttsProvider,
            Authorization = _authorization,
            Parameters = new Dictionary<string, object?>
            {
                ["text"] = text,
                ["voice"] = _voice,
                ["language"] = _settings.TtsLanguage,
                ["stream"] = true,
            },
        };
        return await _calls.InvokeEphemeralStreamAsync(invocation, ct).ConfigureAwait(false);
    }
}
