namespace RedCompute.PluginSdk;

/// <summary>Stable codes of an ephemeral call that did not succeed. They carry no text from the call.</summary>
public static class EphemeralErrorCodes
{
    /// <summary>Only <c>stt</c> and <c>tts</c> may be called ephemerally.</summary>
    public const string CapabilityNotAllowed = "capability_not_allowed";
    /// <summary>No authorization of an open voice session: missing, not issued by RedCompute, or of a session that is over.</summary>
    public const string SessionNotAuthorized = "session_not_authorized";
    /// <summary>The named provider does not exist on this node. An ephemeral call never falls back to another one.</summary>
    public const string ProviderNotFound = "provider_not_found";
    public const string ProviderNotRunning = "provider_not_running";
    /// <summary>Only providers that proxy a local backend can be called ephemerally.</summary>
    public const string ProviderNotSupported = "provider_not_supported";
    public const string ValidationFailed = "validation_failed";
    public const string PrepareFailed = "prepare_failed";
    /// <summary>The backend answered with an error status.</summary>
    public const string BackendError = "backend_error";
    public const string BackendUnavailable = "backend_unavailable";
    /// <summary>The caller or the voice session ended the call.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>The session's aggregate trace could not be created, so nothing ran.</summary>
    public const string TraceUnavailable = "trace_unavailable";
    public const string InternalError = "internal_error";
}

/// <summary>What an ephemeral call measured. Numbers only.</summary>
/// <param name="Duration">From the call to its last byte (or its failure).</param>
/// <param name="FirstByte">From the call to the first byte of the answer, when there was one.</param>
/// <param name="InputBytes">Size of the request body sent to the backend.</param>
/// <param name="OutputBytes">Size of the answer read.</param>
public sealed record EphemeralMetrics(TimeSpan Duration, TimeSpan? FirstByte, long InputBytes, long OutputBytes);

/// <summary>
/// The right of one open voice session to make ephemeral calls. RedCompute creates it with the session and hands it to
/// the voice provider in <see cref="VoiceSessionCreateRequest.CallAuthorization"/>; it cannot be built by a plugin
/// (only RedCompute has a subclass it recognizes), cannot be reused once its session is over, and gives nothing else.
/// </summary>
public abstract class VoiceCallAuthorization
{
    /// <summary>Not for plugins: only RedCompute's own subclass is accepted.</summary>
    protected internal VoiceCallAuthorization() { }
}

/// <summary>
/// One call of <c>stt</c> or <c>tts</c> made on behalf of an open voice session. It leaves no content behind:
/// no job input or result, no output file, no content log, no raw error text. Only measures and error codes are kept,
/// in one aggregate trace per session and capability.
/// </summary>
public sealed class EphemeralInvocation
{
    /// <summary><c>stt</c> or <c>tts</c>.</summary>
    public required string CapabilitySlug { get; init; }

    /// <summary>The provider, named exactly. There is no default and no fallback.</summary>
    public required string ProviderName { get; init; }

    /// <summary>The session's authorization, as it was given in <see cref="VoiceSessionCreateRequest.CallAuthorization"/>.</summary>
    public required VoiceCallAuthorization Authorization { get; init; }

    /// <summary>The provider's input, as for <c>/{slug}/generate</c>. For a streamed <c>tts</c> call it sets <c>stream</c>.</summary>
    public required IReadOnlyDictionary<string, object?> Parameters { get; init; }
}

public sealed class EphemeralResult
{
    public bool Success => ErrorCode is null;
    public string? ErrorCode { get; init; }
    public string? ContentType { get; init; }
    public byte[] Data { get; init; } = [];
    public EphemeralMetrics? Metrics { get; init; }
}

/// <summary>
/// The answer of a streamed call: <see cref="Body"/> yields bytes as the backend produces them, so the first block can
/// be played before the synthesis ends. The caller reads it and disposes it; disposing before the end cuts the call
/// (a barge-in), which is counted as cancelled. The voice session ending cuts it too.
/// </summary>
public sealed class EphemeralStream : IAsyncDisposable
{
    public string? ErrorCode { get; init; }
    public bool Success => ErrorCode is null;
    public string? ContentType { get; init; }
    public Stream Body { get; init; } = Stream.Null;

    public ValueTask DisposeAsync() => Body.DisposeAsync();
}

/// <summary>
/// What a voice session provider may ask of the capabilities: speech to text and text to speech, for its own open
/// session, without leaving the text or the audio in jobs, files or logs. Injected through the provider services and
/// used when a call is made, not when the plugin is built.
/// </summary>
public interface IVoiceCapabilityCalls
{
    /// <summary>An ephemeral call whose whole answer is returned in memory.</summary>
    Task<EphemeralResult> InvokeEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct);

    /// <summary>An ephemeral call whose answer is read as the backend produces it.</summary>
    Task<EphemeralStream> InvokeEphemeralStreamAsync(EphemeralInvocation invocation, CancellationToken ct);
}
