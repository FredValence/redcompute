using System.IO;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;

namespace RedCompute.App.Services;

/// <summary>What an invocation delivers to the caller that is still holding the connection.</summary>
/// <param name="JobId">The job that ran it.</param>
/// <param name="Data">
/// The bytes, positioned at the start. The invocation owns them and disposes them once the delivery callback has
/// returned (or thrown); the callback only reads them and must not keep them.
/// </param>
/// <param name="ContentType">The media type of <paramref name="Data"/>.</param>
/// <param name="ResultJson">The provider's result JSON, when it gave one.</param>
/// <param name="IsProxy">True when the bytes came from a proxy provider's backend.</param>
public sealed record CapabilityPayload(Guid JobId, Stream Data, string ContentType, string? ResultJson, bool IsProxy);

/// <summary>How an invocation ended, for the caller to turn into its own answer.</summary>
public enum CapabilityOutcomeKind
{
    /// <summary>The payload went through the delivery callback; nothing is left to answer.</summary>
    Delivered,
    /// <summary>The job runs in the background (<see cref="CapabilityInvocation.Async"/>).</summary>
    Accepted,
    /// <summary>The provider returned a JSON result and no bytes; see <see cref="CapabilityOutcome.ResultJson"/>.</summary>
    Json,
    /// <summary>The idempotency key matched an earlier job, which is reported instead of running again.</summary>
    IdempotencyReuse,
    /// <summary>The idempotency key matched an earlier job with a different input.</summary>
    IdempotencyConflict,
    /// <summary>The proxy provider's preparation refused the call.</summary>
    PrepareFailed,
    /// <summary>The call failed with <see cref="CapabilityOutcome.ErrorCode"/> and <see cref="CapabilityOutcome.ErrorStatusCode"/>.</summary>
    Failed,
    /// <summary>The backend could not be reached.</summary>
    BackendUnavailable,
    /// <summary>The job was cancelled while it ran, and the caller is still there.</summary>
    JobCancelled,
    /// <summary>The caller went away; there is nobody to answer.</summary>
    CallerAborted,
}

public sealed class CapabilityOutcome
{
    public required CapabilityOutcomeKind Kind { get; init; }
    public Guid? JobId { get; init; }
    public JobStatus? JobStatus { get; init; }
    public Guid? ExistingJobId { get; init; }
    public string? ResultJson { get; init; }
    public string? ErrorCode { get; init; }
    public int? ErrorStatusCode { get; init; }
    public string? Message { get; init; }
}

/// <summary>One call of a capability, with everything the caller resolved beforehand.</summary>
public sealed class CapabilityInvocation
{
    public required string CapabilitySlug { get; init; }

    /// <summary>The provider that serves the call, already chosen (and checked) by the caller.</summary>
    public required IBackendProvider Provider { get; init; }

    /// <summary>The validated input. The invocation may change it (transformations).</summary>
    public required Dictionary<string, object?> Parameters { get; init; }

    public required JobProvenance Provenance { get; init; }
    public PlacementResolution? Placement { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? JobName { get; init; }
    public string? JobRationale { get; init; }

    /// <summary>Returns once the job exists and runs on in the background.</summary>
    public bool Async { get; init; }

    /// <summary>The request headers a proxy provider's backend should see (the <c>X-*</c> ones).</summary>
    public IReadOnlyList<KeyValuePair<string, string[]>> ForwardedHeaders { get; init; } = [];

    /// <summary>
    /// Writes the bytes to the caller. It runs inside the invocation, so a caller that hangs up while it is
    /// written is treated like one that hung up while the work ran.
    /// </summary>
    public Func<CapabilityPayload, Task>? Deliver { get; init; }
}

/// <summary>
/// Runs one call of a capability against a resolved provider: the job record, the provider call (a proxy
/// provider's backend is reached without any HTTP request context), the stored output, the statuses and the cost.
/// Internal to RedCompute.App: it is not offered to plugins.
/// </summary>
public interface ICapabilityInvoker
{
    Task<CapabilityOutcome> InvokeAsync(CapabilityInvocation invocation, CancellationToken ct);
}
