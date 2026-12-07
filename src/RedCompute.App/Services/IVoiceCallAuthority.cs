using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

/// <summary>
/// Decides whether an ephemeral capability call may be made: the authorization must be one RedCompute issued for a
/// voice session that is still open. The grant carries the session's lifetime as a cancellation token, so a call ends
/// with its session.
/// </summary>
public interface IVoiceCallAuthority
{
    /// <summary>The grant for <paramref name="authorization"/> when it is a live session's; else null.</summary>
    VoiceCallGrant? Authorize(VoiceCallAuthorization? authorization);

    /// <summary>Raised once when a session stops being open (closing, closed, or failed to start).</summary>
    event Action<string>? SessionEnded;
}

/// <param name="SessionId">The session the call is made for.</param>
/// <param name="Provenance">The session's provenance, which the aggregate trace inherits.</param>
/// <param name="SessionToken">Cancelled when the session stops being open.</param>
public sealed record VoiceCallGrant(string SessionId, JobProvenance Provenance, CancellationToken SessionToken);

/// <summary>The authorization a <see cref="VoiceSessionCoordinator"/> issues for one session. Only it recognizes it.</summary>
internal sealed class SessionCallAuthorization(string sessionId) : VoiceCallAuthorization
{
    public string SessionId { get; } = sessionId;
}
