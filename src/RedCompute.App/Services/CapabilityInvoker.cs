using System.IO;
using System.Net.Http;
using System.Text.Json;
using RedCompute.App.Api;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

/// <summary>
/// The execution half of <c>POST /{slug}/generate</c>, moved out of the route lambda unchanged in behaviour: job
/// creation with its idempotency answers, the proxy call (<see cref="StreamingProxy"/> without an
/// <c>HttpContext</c>), the synchronous and background executions, output storage, statuses, cost and the log.
/// The route keeps everything that is HTTP: reading the body and headers, placement, provider choice, admission,
/// provenance, and writing the answer.
/// </summary>
public sealed partial class CapabilityInvoker : ICapabilityInvoker
{
    private readonly JobTrackingService _jobs;
    private readonly Action<string, Guid?> _log;
    private readonly string _outputDirectory;
    private readonly Func<Guid, Stream, string?, StoredOutput> _storeOutput;
    private readonly Action<Guid>? _recordCost;
    private readonly CapabilityRegistry? _registry;

    /// <param name="outputDirectory">Where job outputs live (artifact sidecars are written beside them).</param>
    /// <param name="storeOutput">
    /// Writes a job's output file and reports it. The invoker never touches the disk itself: the route's storage
    /// (<c>GenericCapabilityEndpoints.StoreOutput</c>) is the one place that does.
    /// </param>
    /// <param name="recordCost">Estimates and stores the cost of a finished job, when it can be estimated.</param>
    /// <param name="registry">Where ephemeral calls find their provider (an audited call arrives with its provider resolved).</param>
    public CapabilityInvoker(JobTrackingService jobs, Action<string, Guid?> log, string outputDirectory,
        Func<Guid, Stream, string?, StoredOutput> storeOutput, Action<Guid>? recordCost = null,
        CapabilityRegistry? registry = null)
    {
        _jobs = jobs;
        _log = log;
        _outputDirectory = outputDirectory;
        _storeOutput = storeOutput;
        _recordCost = recordCost;
        _registry = registry;
    }

    /// <summary>A job output written to disk.</summary>
    public readonly record struct StoredOutput(string Path, long Size);

    public async Task<CapabilityOutcome> InvokeAsync(CapabilityInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return await InvokeAuditedAsync(invocation, ct);
    }

    private async Task<CapabilityOutcome> InvokeAuditedAsync(CapabilityInvocation invocation, CancellationToken ct)
    {
        if (invocation.Deliver is null)
            throw new ArgumentException("An audited invocation needs a delivery callback", nameof(invocation));
        var slug = invocation.CapabilitySlug;
        var provider = invocation.Provider;
        var body = invocation.Parameters;
        var provenance = invocation.Provenance;
        var idempotencyKey = invocation.IdempotencyKey;

        JobRecord job;
        try
        {
            job = _jobs.CreateJob(new JobSubmission(
                slug, provider.Name, JsonSerializer.Serialize(body), provenance,
                idempotencyKey, invocation.JobName, invocation.JobRationale, Placement: invocation.Placement));
        }
        catch (IdempotencyConflictException ex)
        {
            return new CapabilityOutcome
            {
                Kind = CapabilityOutcomeKind.IdempotencyConflict,
                Message = ex.Message,
                ExistingJobId = ex.ExistingJobId,
            };
        }

        if (job.IsIdempotencyReuse)
            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.IdempotencyReuse, JobId = job.Id, JobStatus = job.Status };

        _jobs.StartInvocation(job.Id, provenance,
            provenance.Trace.ParentJobId != null ? JobEventKind.Rerun : JobEventKind.Started);

        var firstParam = body.GetValueOrDefault("prompt")?.ToString()
            ?? body.GetValueOrDefault("text")?.ToString() ?? "";
        _log($"[{slug}] Job {job.Id} started: \"{Truncate(firstParam, 60)}\"", job.Id);

        // Check if this is a proxy provider
        var isProxy = provider is IPluginProvider px && px.IsProxy;
        var proxyUrl = provider.GetProxyTargetUrl();

        if (isProxy && proxyUrl != null)
            return await InvokeProxyAsync(invocation, job, provider, proxyUrl, body, ct);

        var request = GenericCapabilityEndpoints.CreateProviderRequest(
            job, slug, body, idempotencyKey, provenance, provider, _jobs);

        if (invocation.Async)
        {
            // The request returns 202 now, so only cancelling the job can stop this
            // invocation: DELETE /jobs/{id} marks it cancelled, which cancels the scope.
            var asyncExecution = _jobs.BeginExecution(job.Id);
            _ = Task.Run(async () =>
            {
                using var execution = asyncExecution;
                try
                {
                    var result = await provider.ExecuteAsync(request, execution.Token);
                    await HandleResultAsync(job.Id, slug, result);
                }
                catch (OperationCanceledException) when (execution.Token.IsCancellationRequested)
                {
                    if (_jobs.GetJob(job.Id)?.Status != JobStatus.Cancelled)
                        _jobs.MarkCancelled(job.Id);
                }
                catch (Exception ex)
                {
                    _jobs.TryMarkFailedUnlessCancelled(job.Id, ex.Message, ex.ToString());
                    _log($"[{slug}] Job {job.Id} failed: {ex.Message}", job.Id);
                }
            });

            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.Accepted, JobId = job.Id };
        }

        // Synchronous execution: the caller hanging up or the job being cancelled both stop it.
        using var syncExecution = _jobs.BeginExecution(job.Id, ct);
        try
        {
            var result = await provider.ExecuteAsync(request, syncExecution.Token);
            if (result is { Success: true, OutputStream: not null })
            {
                await using var outputStream = result.OutputStream;
                var (path, size) = _storeOutput(job.Id, outputStream, result.ContentType);
                JobArtifactStore.Save(job.Id, _outputDirectory, path, result.ContentType,
                    result.PrimaryOutputName, result.PrimaryFileName, result.ExtraOutputs);
                _jobs.TryMarkCompletedUnlessCancelled(job.Id, path, size, result.ContentType, result.ResultJson);
                _recordCost?.Invoke(job.Id);
                _log($"[{slug}] Job {job.Id} completed ({size / 1024}KB)", job.Id);

                outputStream.Position = 0;
                await invocation.Deliver(new CapabilityPayload(job.Id, outputStream,
                    result.ContentType ?? "application/octet-stream", result.ResultJson, IsProxy: false));
                return new CapabilityOutcome { Kind = CapabilityOutcomeKind.Delivered, JobId = job.Id };
            }
            else if (result is { Success: true, ResultJson: not null })
            {
                _jobs.TryMarkCompletedUnlessCancelled(job.Id, resultJson: result.ResultJson);
                _recordCost?.Invoke(job.Id);
                return new CapabilityOutcome { Kind = CapabilityOutcomeKind.Json, JobId = job.Id, ResultJson = result.ResultJson };
            }
            else
            {
                var errorCode = result?.ErrorCode ?? "generation_failed";
                var errorStatus = result?.ErrorStatusCode ?? 500;
                _jobs.TryMarkFailedUnlessCancelled(job.Id, result?.ErrorMessage ?? "Generation failed", resultJson: result?.ResultJson);
                return new CapabilityOutcome
                {
                    Kind = CapabilityOutcomeKind.Failed,
                    JobId = job.Id,
                    ErrorCode = errorCode,
                    ErrorStatusCode = errorStatus,
                    Message = result?.ErrorMessage ?? "Generation failed",
                };
            }
        }
        catch (HttpRequestException ex)
        {
            _jobs.TryMarkFailedUnlessCancelled(job.Id, ex.Message, ex.ToString());
            _ = provider.GetStatusAsync();
            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.BackendUnavailable, JobId = job.Id, Message = ex.Message };
        }
        catch (OperationCanceledException) when (syncExecution.Token.IsCancellationRequested)
        {
            if (_jobs.GetJob(job.Id)?.Status != JobStatus.Cancelled)
                _jobs.MarkCancelled(job.Id);
            if (ct.IsCancellationRequested)
                return new CapabilityOutcome { Kind = CapabilityOutcomeKind.CallerAborted, JobId = job.Id };
            return new CapabilityOutcome
            {
                Kind = CapabilityOutcomeKind.JobCancelled,
                JobId = job.Id,
                Message = $"Job {job.Id} was cancelled",
            };
        }
        catch (Exception ex)
        {
            _jobs.TryMarkFailedUnlessCancelled(job.Id, ex.Message, ex.ToString());
            _log($"[{slug}] Job {job.Id} failed: {ex.Message}", job.Id);
            return new CapabilityOutcome
            {
                Kind = CapabilityOutcomeKind.Failed,
                JobId = job.Id,
                ErrorCode = "generation_failed",
                ErrorStatusCode = 500,
                Message = ex.Message,
            };
        }
    }

    private async Task<CapabilityOutcome> InvokeProxyAsync(CapabilityInvocation invocation, JobRecord job,
        IBackendProvider provider, string proxyUrl, Dictionary<string, object?> body, CancellationToken ct)
    {
        var slug = invocation.CapabilitySlug;
        var backendPath = "/generate";
        if (provider is IPluginProvider proxyPlugin)
        {
            backendPath = proxyPlugin.ProxyGeneratePath;
            body = proxyPlugin.TransformParameters(body);

            var prepareError = await proxyPlugin.PrepareAsync(body, proxyUrl, ct);
            if (prepareError != null)
            {
                _jobs.TryMarkFailedUnlessCancelled(job.Id, prepareError);
                _log($"[{slug}] Job {job.Id} prepare failed: {prepareError}", job.Id);
                return new CapabilityOutcome { Kind = CapabilityOutcomeKind.PrepareFailed, JobId = job.Id, Message = prepareError };
            }
        }
        try
        {
            var (data, contentType) = await StreamingProxy.FetchFromPathAsync(
                invocation.ForwardedHeaders, proxyUrl, backendPath, body,
                (provider as IServiceProxyClient)?.ProxyClient, ct);
            await using var ownedData = data; // the invocation owns the bytes on both paths (see CapabilityPayload)
            var (outputPath, size) = _storeOutput(job.Id, data, contentType);
            _jobs.TryMarkCompletedUnlessCancelled(job.Id, outputPath, size, contentType);
            _recordCost?.Invoke(job.Id);
            _log($"[{slug}] Job {job.Id} completed ({size / 1024}KB)", job.Id);

            data.Position = 0;
            await invocation.Deliver!(new CapabilityPayload(job.Id, data, contentType, null, IsProxy: true));
            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.Delivered, JobId = job.Id };
        }
        catch (HttpRequestException ex)
        {
            _jobs.TryMarkFailedUnlessCancelled(job.Id, ex.Message, ex.ToString());
            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.BackendUnavailable, JobId = job.Id, Message = ex.Message };
        }
        catch (TaskCanceledException)
        {
            _jobs.MarkCancelled(job.Id);
            return new CapabilityOutcome { Kind = CapabilityOutcomeKind.CallerAborted, JobId = job.Id };
        }
    }

    private async Task HandleResultAsync(Guid jobId, string slug, JobResult? result)
    {
        if (_jobs.GetJob(jobId)?.Status == JobStatus.Cancelled)
        {
            if (result?.OutputStream is not null)
                await result.OutputStream.DisposeAsync();
            _log($"[{slug}] Ignored terminal result for cancelled job {jobId}", jobId);
            return;
        }

        if (result is { Success: true, OutputStream: not null })
        {
            await using var outputStream = result.OutputStream;
            var (path, size) = _storeOutput(jobId, outputStream, result.ContentType);
            JobArtifactStore.Save(jobId, _outputDirectory, path, result.ContentType,
                result.PrimaryOutputName, result.PrimaryFileName, result.ExtraOutputs);
            _jobs.TryMarkCompletedUnlessCancelled(jobId, path, size, result.ContentType, result.ResultJson);
            _log($"[{slug}] Job {jobId} completed ({size / 1024}KB)", jobId);
        }
        else if (result is { Success: true })
        {
            _jobs.TryMarkCompletedUnlessCancelled(jobId, resultJson: result.ResultJson);
            _log($"[{slug}] Job {jobId} completed", jobId);
        }
        else
        {
            _jobs.TryMarkFailedUnlessCancelled(jobId, result?.ErrorMessage ?? "Generation failed", resultJson: result?.ResultJson);
            _log($"[{slug}] Job {jobId} failed: {result?.ErrorMessage}", jobId);
            return;
        }

        // Estimate cost after completion (job now has CompletedAt and DurationMs)
        if (_jobs.GetJob(jobId) != null)
            _recordCost?.Invoke(jobId);
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";
}
