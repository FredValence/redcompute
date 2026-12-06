using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.Hardware;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static class GenericCapabilityEndpoints
{
    private static readonly string OutputDir = JobApiResponse.OutputDirectory;

    private static HardwareMonitorService? _hardwareMonitor;
    private static RedComputeConfig? _config;
    private static CapabilityRegistry? _registry;

    public static void Map(WebApplication app, EndpointRegistry endpoints, CapabilityRegistry registry,
        JobTrackingService jobTracker, Action<string, Guid?> log,
        HardwareMonitorService? hardwareMonitor = null, RedComputeConfig? config = null, INodeRegistry? nodes = null,
        ICapabilityInvoker? invoker = null)
    {
        _hardwareMonitor = hardwareMonitor;
        _config = config;
        _registry = registry;
        Directory.CreateDirectory(OutputDir);
        invoker ??= new CapabilityInvoker(jobTracker, (message, jobId) => log(message, jobId), OutputDir, StoreOutput,
            jobId => RecordJobCost(jobTracker, jobId, nodes));

        foreach (var (capSlug, capability) in registry.Capabilities)
        {
            if (capSlug == "ai-session" || capability.IsExternal) continue;

            var slug = capSlug;

            // POST /{slug}/generate — universal work endpoint
            var generateEndpoint = endpoints.MapPost($"/{slug}/generate",
                $"Generate {slug} output via the active provider. Body parameters come from the provider's input schema (see the capability entry in /discover).",
                async (HttpContext ctx) =>
            {
                ctx.Items["Telemetry.Kind"] = "job";

                var entry = registry.Get(slug);
                if (entry == null)
                    return Error(503, "provider_not_configured", $"Capability '{slug}' is not configured");

                if (entry.IsSleeping)
                    return Error(503, "capability_sleeping", $"'{slug}' is sleeping. Wake it via POST /control/wake/{slug}");

                var (body, bodyError) = await ReadJsonBody(ctx);
                if (bodyError is not null)
                    return Error(400, "invalid_json", bodyError);
                // nodeId only, validated and checked against the registry and against what the caller may
                // use (NodeAccess). Taken out of the body so the provider, its schema validation and the job
                // input see exactly what they did. With no nodeId the work runs on node zero: Automatic routes
                // every caller there (design 3.3 without the GPU preference, so a remote node runs work only
                // when it is named). The resolved node goes to the provider resolver, which gives that node's
                // provider (design 3.1), and to the job (placement.resolved); a request without placement
                // records nothing new.
                PlacementResolution? resolved = null;
                if (body.Remove(PlacementRequest.Member, out var placementValue) && placementValue is JsonElement placementElement)
                {
                    if (!PlacementParser.TryParseValue(placementElement, PlacementRoute.Generate, conversationOnly: false,
                            out var placement, out var placementError))
                        return placementError!.ToResult();
                    string? nodeId = null;
                    if (placement is not null && PlacementParser.ResolveNode(placement, nodes, ctx.User, out nodeId) is { } nodeError)
                        return nodeError.ToResult();
                    resolved = PlacementParser.Resolution(nodeId, nodes);
                }

                var requestedProvider = ProviderResolver.GetRequestedProvider(ctx, body);
                var (provider, providerError) = ProviderResolver.Resolve(entry, requestedProvider, slug, resolved, nodes, ctx.User);
                if (providerError != null) return providerError;
                if (provider == null)
                    return Error(503, "provider_not_configured", $"No provider configured for '{slug}'");

                ProviderResolver.StripProviderFromBody(body);
                var jobName = body.GetValueOrDefault("name")?.ToString()
                    ?? ctx.Request.Headers["X-Job-Name"].FirstOrDefault();
                var jobRationale = body.GetValueOrDefault("rationale")?.ToString()
                    ?? ctx.Request.Headers["X-Job-Rationale"].FirstOrDefault();
                body.Remove("name");
                body.Remove("rationale");



                // Validate against provider's declared schema
                if (provider is IPluginProvider plugin)
                {
                    var validationErrors = ValidateAgainstSchema(body, plugin.InputParameters);
                    var customErrors = plugin.ValidateParameters(body);
                    foreach (var kv in customErrors) validationErrors[kv.Key] = kv.Value;

                    if (validationErrors.Count > 0)
                        return Results.Json(new ErrorResponse
                        {
                            Error = "validation_failed",
                            Message = "One or more parameters are invalid",
                            Fields = validationErrors
                        }, statusCode: 422);
                }

                // A fresh Running reading from the status poll admits at once; otherwise the provider is
                // asked, so a provider known to be down is confirmed down and one started since is admitted.
                var status = await registry.ProviderStatuses.AdmissionStatusAsync(provider);
                if (status != BackendStatus.Running)
                    return provider is RemoteNodeProvider remote
                        ? NotRunningOnNode(remote, slug, status)
                        : NotRunning(provider, status, $"Backend for '{slug}' is {status}. Start via POST /control/start/{slug}");

                var idempotencyKey = ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault();

                JobProvenance provenance;
                try
                {
                    provenance = await ProvenanceCapture.ResolveAsync(ctx, $"/{slug}/generate");
                }
                catch (JobProvenanceValidationException ex)
                {
                    return Error(422, "invalid_provenance", ex.Message);
                }

                var outcome = await invoker.InvokeAsync(new CapabilityInvocation
                {
                    CapabilitySlug = slug,
                    Provider = provider,
                    Parameters = body,
                    Provenance = provenance,
                    Placement = resolved,
                    IdempotencyKey = idempotencyKey,
                    JobName = jobName,
                    JobRationale = jobRationale,
                    Async = IsAsyncRequested(ctx),
                    ForwardedHeaders = ForwardedHeaders(ctx),
                    Deliver = payload => DeliverAsync(ctx, payload),
                }, ctx.RequestAborted);

                return AnswerFor(ctx, outcome);
            })
                .WithParam("async", "boolean", description: "Fire-and-forget: returns 202 with a job id instead of streaming the result", location: ParamLocation.Query)
                .WithParam("Authorization", "string", description: "Preferred provenance and authentication: Bearer <signed suite execution token>. AI session processes receive the token in REDLEAF_EXECUTION_TOKEN; send it unchanged, inspect it through GET /auth/execution-context, and verify resulting jobs through GET /jobs?executionId=<id>.", location: ParamLocation.Header)
                .WithParam("X-Async", "string", description: "Set to 'true' as an alternative to ?async", location: ParamLocation.Header)
                .WithParam("X-Compute-Provenance", "string", description: "Legacy fallback for an authenticated RedLeaf service when no signed execution token can be resolved. Never combine it with an execution bearer token.", location: ParamLocation.Header)
                .WithParam("X-System-Reason", "string", description: "Required explicit reason when a direct request has no real user beneficiary", location: ParamLocation.Header)
                .WithParam("X-Idempotency-Key", "string", description: "Dedupe key — repeated requests with the same key reuse the original job", location: ParamLocation.Header)
                .WithParam("X-Job-Name", "string", description: "Human-readable job name (body 'name' takes precedence)", location: ParamLocation.Header)
                .WithParam("X-Job-Rationale", "string", description: "Why the job was queued (body 'rationale' takes precedence)", location: ParamLocation.Header)
                .WithParam("X-Provider", "string", description: "Provider to use for this request (body 'provider' takes precedence)", location: ParamLocation.Header)
                .WithParam("placement", "object", description: "Where the job runs: {nodeId}, a /nodes id or 'local' (null or absent: this node). Only nodeId is accepted on this route; any other member is 422 placement_member_not_supported, an unknown node 404 node_not_found. It is not passed to the provider and not part of the job input; the job records where it ran as placement.resolved {nodeId, why: explicit|default|local|gpu} (GET /jobs/{id}).", location: ParamLocation.Body);


            if (capability.ActiveProvider is IPluginProvider structured &&
                structured.RequestSchema is not null && structured.ResponseSchema is not null)
            {
                generateEndpoint.WithRequestBody(structured.RequestSchema)
                    .WithResponse(structured.ResponseSchema);
            }
            // GET /{slug}/jobs/{id}/progress
            var progressEndpoint = endpoints.MapGet($"/{slug}/jobs/{{id:guid}}/progress",
                $"Progress for a {slug} job. Additive response fields: terminal; stage (admitted, waiting, executing, completed, failed, cancelled, skipped, timed_out); parsed-object result; service-relative outputs; and links.", async (Guid id, HttpContext ctx) =>
            {
                var job = jobTracker.GetJob(id);
                if (job == null)
                    return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
                if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();
                if (!JobLongPoll.TryParse(ctx, out var waitSeconds, out var waitError)) return waitError!;

                if (!JobTrackingService.IsTerminal(job.Status))
                    await JobLongPoll.WaitAsync(jobTracker, id, waitSeconds, ctx.RequestAborted);

                job = jobTracker.GetJob(id);
                if (job == null)
                    return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
                if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();

                return Results.Ok(JobApiResponse.Progress(job, nodes: nodes));
            });
            progressEndpoint
                .WithParam("waitSeconds", "integer", description: "Server-side terminal long-poll duration. Returns immediately when terminal; otherwise waits until terminal or timeout. Clamped to 0..60; non-numeric values return 400.", defaultValue: 0, location: ParamLocation.Query)
                .WithResponse(JobApiResponse.ProgressSchema);

            // GET /{slug}/jobs/{id}/output
            endpoints.MapGet($"/{slug}/jobs/{{id:guid}}/output",
                $"Download the output of a completed {slug} job", async (HttpContext ctx, Guid id, string? artifact, int? clip) =>
            {
                var job = jobTracker.GetJob(id);
                if (job == null)
                    return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });

                if (job.Status is JobStatus.Running or JobStatus.Queued)
                    return Results.Json(new { error = "not_ready", message = "Job is still running", progress = job.Progress }, statusCode: 409);

                if (job.Status == JobStatus.Failed)
                    return Error(410, "job_failed", job.ErrorMessage ?? "Job failed");

                if (job.OutputLocation == null || !File.Exists(job.OutputLocation))
                {
                    if (job.ResultJson != null)
                        return Results.Text(job.ResultJson, "application/json");
                    return Error(404, "output_not_found", "Output file not available");
                }

                JobArtifactLocation? selected;
                try
                {
                    selected = JobArtifactStore.Resolve(
                        id, OutputDir, job.OutputLocation, job.OutputContentType, artifact, clip);
                }
                catch (InvalidDataException ex)
                {
                    return Error(400, "invalid_artifact", ex.Message);
                }
                if (selected is null)
                    return Error(404, "artifact_not_found", $"Artifact '{artifact ?? (clip.HasValue ? $"clip-{clip}" : "primary")}' is not available for job {id}");

                ctx.Response.ContentType = selected.ContentType;
                if (job.ResultJson != null)
                    ctx.Response.Headers["X-Result-Json"] = job.ResultJson;
                if (!string.IsNullOrWhiteSpace(selected.FileName))
                    ctx.Response.Headers.ContentDisposition = $"inline; filename=\"{selected.FileName.Replace("\"", "", StringComparison.Ordinal)}\"";
                await using var stream = File.OpenRead(selected.Path);
                await stream.CopyToAsync(ctx.Response.Body);
                return Results.Empty;
            })
                .WithParam("artifact", "string",
                    description: "Stable named artifact selector from resultJson. Omit for primary. Named artifacts survive process restarts through a sidecar manifest.",
                    location: ParamLocation.Query)
                .WithParam("clip", "integer",
                    description: "Legacy variation index alias: 0 or omitted = primary clip, 1..N = additional clips. Prefer artifact names from resultJson.",
                    location: ParamLocation.Query);
        }

        // Structured capability metadata and bounded provider diagnostics.
        foreach (var (capSlug, capability) in registry.Capabilities)
        {
            var schemaProvider = capability.ActiveProvider as IPluginProvider;
            if (schemaProvider?.ContractVersion is null ||
                schemaProvider.RequestSchema is null ||
                schemaProvider.ResponseSchema is null)
                continue;

            var slug = capSlug;
            endpoints.MapGet($"/{slug}/contract",
                $"Complete machine-readable {slug} request and response contract", () =>
                Results.Ok(new
                {
                    slug,
                    version = schemaProvider.ContractVersion,
                    request = schemaProvider.RequestSchema,
                    response = schemaProvider.ResponseSchema,
                    notes = new
                    {
                        confidence = "Distribution concentration, not probability of correctness.",
                        actionAuthority = "A decision result is advisory and grants no authority to act.",
                    },
                }));

            endpoints.MapGet($"/{slug}/status",
                $"Detailed readiness and model status for {slug}", async (HttpContext ctx) =>
            {
                var requested = ProviderResolver.GetRequestedProvider(ctx);
                var (provider, error) = ProviderResolver.Resolve(capability, requested, slug);
                if (error is not null) return error;
                if (provider is IProviderStatusDetails details)
                    return Results.Ok(await details.GetStatusDetailsAsync(ctx.RequestAborted));
                return Results.Ok(new
                {
                    provider = provider?.Name,
                    status = provider is null
                        ? BackendStatus.Stopped.ToString()
                        : (await provider.GetStatusAsync(ctx.RequestAborted)).ToString(),
                });
            }).WithParam("X-Provider", "string",
                description: "Provider to inspect", location: ParamLocation.Header);

            endpoints.MapPost($"/{slug}/validate",
                $"Run one synchronous, bounded, job-backed provider validation for {slug}",
                (HttpContext ctx) => RunProviderValidationAsync(
                    ctx, slug, capability, jobTracker, log))
                .WithParam("X-Provider", "string",
                    description: "Provider to validate", location: ParamLocation.Header)
                .WithResponse(ProviderValidationContract.ResponseSchema);
        }

        // Proxy catch-all: /{slug}/{**path} for providers with GetProxyTargetUrl
        foreach (var (capSlug, _) in registry.Capabilities)
        {
            if (capSlug == "ai-session") continue;

            var slug = capSlug;
            endpoints.Describe("ANY", $"/{slug}/{{**path}}",
                $"Proxy passthrough to the active {slug} backend (when the provider exposes one). Known routes (generate, jobs/*) are served directly.");
            app.Map($"/{slug}/{{**path}}", (HttpContext ctx, string? path) =>
                HandleUnmatchedCapabilityPathAsync(ctx, slug, path, registry.Get(slug), log));
        }

        // Let each IPluginProvider with ICustomEndpointProvider register its custom endpoints
        foreach (var (_, entry) in registry.Capabilities)
        {
            foreach (var provider in entry.Providers.Values)
            {
                if (provider is ICustomEndpointProvider customProvider)
                    customProvider.MapCustomEndpoints(app);
            }
        }
    }

    /// <summary>
    /// Serves every <c>/{slug}/...</c> path that no explicit capability route matched.
    /// Only a proxy provider (<see cref="IPluginProvider.IsProxy"/>) gives such a path a
    /// meaning, so the outcome is: forward to a live proxy backend; 503 when the proxy
    /// backend is the route owner but is not available; otherwise 404, because the path
    /// is simply not a route and must not masquerade as a provider outage.
    /// </summary>
    internal static async Task<IResult> HandleUnmatchedCapabilityPathAsync(
        HttpContext ctx,
        string slug,
        string? path,
        CapabilityEntry? entry,
        Action<string, Guid?> log)
    {
        // Known endpoint patterns (generate, jobs) are served by explicit routes; reaching
        // here means the method or the parameters did not match them.
        if (path != null && (path.StartsWith("jobs/", StringComparison.Ordinal) || path == "generate"))
            return RouteNotFound(ctx);

        var provider = entry?.ActiveProvider;
        var proxyUrl = provider?.GetProxyTargetUrl();
        if (proxyUrl != null)
        {
            await StreamingProxy.ForwardRawAsync(ctx, proxyUrl, path, log, (provider as IServiceProxyClient)?.ProxyClient);
            return Results.Empty;
        }

        if (provider is null)
        {
            // A configured-but-inactive proxy provider would own this path once selected.
            var hasProxyProvider = entry?.Providers.Values
                .Any(candidate => candidate is IPluginProvider { IsProxy: true }) == true;
            return hasProxyProvider
                ? Error(503, "provider_not_configured",
                    $"No active provider for '{slug}', so '/{slug}/{path}' cannot be proxied")
                : RouteNotFound(ctx);
        }

        if (provider is not IPluginProvider { IsProxy: true })
            return RouteNotFound(ctx);

        if (entry!.IsSleeping)
            return Error(503, "capability_sleeping",
                $"'{slug}' is sleeping. Wake it via POST /control/wake/{slug}");

        var status = await provider.GetStatusAsync(ctx.RequestAborted);
        return NotRunning(provider, status,
            $"Backend '{provider.Name}' for '{slug}' is {status} and cannot serve '/{slug}/{path}'. Start via POST /control/start/{slug}");
    }

    private static IResult RouteNotFound(HttpContext ctx) =>
        Error(404, "not_found",
            $"No route {ctx.Request.Method} {ctx.Request.Path}. See GET /discover.");

    internal static async Task<IResult> RunProviderValidationAsync(
        HttpContext ctx,
        string slug,
        CapabilityEntry capability,
        JobTrackingService jobTracker,
        Action<string, Guid?> log)
    {
        ctx.Items["Telemetry.Kind"] = "job";
        var admissionError = await ValidateValidationBodyAsync(ctx);
        if (admissionError is not null) return admissionError;

        var requested = ProviderResolver.GetRequestedProvider(ctx);
        var (provider, error) = ProviderResolver.Resolve(capability, requested, slug);
        if (error is not null) return error;
        if (provider is not IProviderSelfValidator validator)
            return Error(501, "validation_not_supported",
                $"Provider '{provider?.Name}' does not expose bounded validation");
        var validationStatus = await provider.GetStatusAsync(ctx.RequestAborted);
        if (validationStatus != BackendStatus.Running)
            return NotRunning(provider, validationStatus,
                $"Backend for '{slug}' is not running");

        JobProvenance provenance;
        try
        {
            provenance = await ProvenanceCapture.ResolveAsync(ctx, $"/{slug}/validate");
        }
        catch (JobProvenanceValidationException ex)
        {
            return Error(422, "invalid_provenance", ex.Message);
        }

        var inputJson = JsonSerializer.Serialize(new
        {
            operation = "provider-validation",
            route = $"/{slug}/validate",
            contractVersion = (provider as IPluginProvider)?.ContractVersion,
        });
        var job = jobTracker.CreateJob(new JobSubmission(
            slug, provider.Name, inputJson, provenance,
            Name: $"{slug} provider validation",
            Rationale: "Bounded real-provider contract validation"));
        jobTracker.StartInvocation(job.Id, provenance);
        var startedAt = jobTracker.GetJob(job.Id)?.StartedAt ?? DateTimeOffset.UtcNow;
        var context = new ProviderValidationContext(
            job.Id, job.QueuedAt, startedAt, provenance);
        log($"[{slug}] Validation job {job.Id} started", job.Id);

        try
        {
            var result = await validator.ValidateProviderAsync(context, ctx.RequestAborted);
            var resultJson = ValidationResultJson(result);
            var validation = JsonSerializer.Deserialize<JsonElement>(resultJson);
            if (validation.ValueKind != JsonValueKind.Object)
                throw new JsonException("Provider validation result must be a JSON object");

            if (result.Success)
            {
                if (!jobTracker.TryMarkCompletedUnlessCancelled(
                        job.Id, contentType: "application/json", resultJson: resultJson))
                    return ValidationCancelled(job.Id);
                log($"[{slug}] Validation job {job.Id} completed", job.Id);
                return Results.Json(new { jobId = job.Id, validation },
                    statusCode: result.StatusCode);
            }

            var errorCode = result.ErrorCode ?? "provider_validation_failed";
            var message = result.Message ?? "Provider validation failed";
            if (!jobTracker.TryMarkFailedUnlessCancelled(
                    job.Id, message, errorCode, resultJson))
                return ValidationCancelled(job.Id);
            log($"[{slug}] Validation job {job.Id} failed: {errorCode}", job.Id);
            return Results.Json(new
            {
                jobId = job.Id,
                error = errorCode,
                message,
                validation,
            }, statusCode: result.StatusCode);
        }
        catch (OperationCanceledException)
        {
            if (jobTracker.GetJob(job.Id)?.Status != JobStatus.Cancelled)
                jobTracker.MarkCancelled(job.Id);
            return ValidationCancelled(job.Id);
        }
        catch (Exception ex)
        {
            const string errorCode = "provider_validation_exception";
            var resultJson = JsonSerializer.Serialize(new
            {
                ok = false,
                error = errorCode,
                message = ex.Message,
            });
            if (!jobTracker.TryMarkFailedUnlessCancelled(
                    job.Id, ex.Message, errorCode, resultJson))
                return ValidationCancelled(job.Id);
            log($"[{slug}] Validation job {job.Id} failed: {errorCode}", job.Id);
            return Results.Json(new
            {
                jobId = job.Id,
                error = errorCode,
                message = ex.Message,
                validation = JsonSerializer.Deserialize<JsonElement>(resultJson),
            }, statusCode: 500);
        }
    }

    private static string ValidationResultJson(ProviderValidationResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.ResultJson))
        {
            using var parsed = JsonDocument.Parse(result.ResultJson);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("Provider validation result must be a JSON object");
            return parsed.RootElement.GetRawText();
        }

        return JsonSerializer.Serialize(new
        {
            ok = result.Success,
            error = result.Success ? null : result.ErrorCode ?? "provider_validation_failed",
            message = result.Message,
        });
    }

    private static IResult ValidationCancelled(Guid jobId)
        => Results.Json(new
        {
            jobId,
            error = "job_cancelled",
            message = "Validation job was cancelled",
        }, statusCode: 409);

    private static async Task<IResult?> ValidateValidationBodyAsync(HttpContext ctx)
    {
        const int maxBytes = 4096;
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        while (true)
        {
            var read = await ctx.Request.Body.ReadAsync(chunk, ctx.RequestAborted);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                return Error(413, "validation_request_too_large",
                    $"Validation request body must be empty or at most {maxBytes} bytes");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0) return null;
        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Error(422, "validation_failed",
                    "Validation request body must be an empty object");
            if (document.RootElement.EnumerateObject().Any())
                return Error(422, "validation_failed",
                    "Validation request body does not accept fields; select providers with X-Provider");
            return null;
        }
        catch (JsonException ex)
        {
            return Error(400, "invalid_json", ex.Message);
        }
    }


    /// <summary>Estimates and stores the cost of a finished job, when the registry and the hardware allow it.</summary>
    internal static void RecordJobCost(JobTrackingService jobTracker, Guid jobId, INodeRegistry? nodes)
    {
        var job = jobTracker.GetJob(jobId);
        if (job == null || _registry == null) return;
        var cost = EstimateJobCost(job, _registry, nodes);
        if (cost.HasValue) jobTracker.SetJobCost(jobId, cost.Value);
    }

    private static IReadOnlyList<KeyValuePair<string, string[]>> ForwardedHeaders(HttpContext ctx)
        => [.. StreamingProxy.ForwardedHeaders(ctx.Request)];

    private static async Task DeliverAsync(HttpContext ctx, CapabilityPayload payload)
    {
        ctx.Response.ContentType = payload.ContentType;
        ctx.Response.Headers["X-Job-Id"] = payload.JobId.ToString();
        if (payload.IsProxy)
            ctx.Response.ContentLength = payload.Data.Length;
        else if (payload.ResultJson != null)
            ctx.Response.Headers["X-Result-Json"] = payload.ResultJson;
        await payload.Data.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        if (payload.IsProxy)
            await payload.Data.DisposeAsync();
    }

    private static IResult AnswerFor(HttpContext ctx, CapabilityOutcome outcome)
    {
        switch (outcome.Kind)
        {
            case CapabilityOutcomeKind.IdempotencyConflict:
                return Results.Conflict(new
                {
                    error = "idempotency_conflict",
                    message = outcome.Message,
                    existingJobId = outcome.ExistingJobId,
                });
            case CapabilityOutcomeKind.IdempotencyReuse:
                return Results.Json(new { jobId = outcome.JobId, status = outcome.JobStatus.ToString(), idempotentReuse = true },
                    statusCode: outcome.JobStatus is JobStatus.Running or JobStatus.Queued ? 202 : 200);
            case CapabilityOutcomeKind.PrepareFailed:
                return Error(422, "prepare_failed", outcome.Message!);
            case CapabilityOutcomeKind.Accepted:
                return Results.Json(new { jobId = outcome.JobId, status = "running" }, statusCode: 202);
            case CapabilityOutcomeKind.Json:
                ctx.Response.Headers["X-Job-Id"] = outcome.JobId.ToString();
                try { return Results.Json(JsonSerializer.Deserialize<object>(outcome.ResultJson!)); }
                catch { return Results.Text(outcome.ResultJson!, "application/json"); }
            case CapabilityOutcomeKind.Failed:
                return Error(outcome.ErrorStatusCode ?? 500, outcome.ErrorCode ?? "generation_failed", outcome.Message ?? "Generation failed");
            case CapabilityOutcomeKind.BackendUnavailable:
                return Error(502, "backend_unavailable", $"Backend connection failed: {outcome.Message}");
            case CapabilityOutcomeKind.JobCancelled:
                ctx.Response.Headers["X-Job-Id"] = outcome.JobId.ToString();
                return Error(409, "job_cancelled", outcome.Message!);
            default: // Delivered, CallerAborted: the answer is already written, or nobody is left to read it.
                return Results.Empty;
        }
    }

    internal static Dictionary<string, string> ValidateAgainstSchema(
        Dictionary<string, object?> body, Dictionary<string, ParameterSchema> schema)
    {
        var errors = new Dictionary<string, string>();
        foreach (var (name, param) in schema)
        {
            if (!param.Required) continue;
            var present = !IsEmpty(body.GetValueOrDefault(name));
            if (!present && param.Type == "file")
                present = !IsEmpty(body.GetValueOrDefault(name + "_base64"));
            if (!present)
                errors[name] = "required";
        }
        return errors;
    }

    private static bool IsEmpty(object? val)
    {
        if (val == null) return true;
        if (val is string s) return string.IsNullOrWhiteSpace(s);
        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Null || je.ValueKind == JsonValueKind.Undefined) return true;
            if (je.ValueKind == JsonValueKind.String) return string.IsNullOrWhiteSpace(je.GetString());
        }
        return false;
    }

    internal static string ExtensionFor(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "video/mp4" => ".mp4",
        "audio/flac" => ".flac",
        "audio/wav" => ".wav",
        "audio/mpeg" => ".mp3",
        "audio/ogg" => ".ogg",
        "audio/opus" => ".opus",
        "application/json" => ".json",
        _ => ".bin"
    };

    /// <summary>Writes a job's output file under the output folder.</summary>
    internal static CapabilityInvoker.StoredOutput StoreOutput(Guid jobId, Stream data, string? contentType)
    {
        var path = Path.Combine(OutputDir, $"{jobId}{ExtensionFor(contentType)}");
        using (var fs = File.Create(path))
        {
            data.Position = 0;
            data.CopyTo(fs);
        }
        return new CapabilityInvoker.StoredOutput(path, new FileInfo(path).Length);
    }

    private static async Task<(Dictionary<string, object?> Body, string? Error)> ReadJsonBody(HttpContext ctx)
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<Dictionary<string, object?>>(
                ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return (body ?? new(), null);
        }
        catch (JsonException ex) { return (new(), ex.Message); }
    }

    internal static bool IsAsyncRequested(HttpContext ctx)
    {
        if (ctx.Request.Query.TryGetValue("async", out var values))
        {
            var value = values.FirstOrDefault();
            return string.IsNullOrEmpty(value) ||
                   string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(ctx.Request.Headers["X-Async"].FirstOrDefault(),
            "true", StringComparison.OrdinalIgnoreCase);
    }

    internal static JobRequest CreateProviderRequest(
        JobRecord job,
        string capabilitySlug,
        Dictionary<string, object?> parameters,
        string? idempotencyKey,
        JobProvenance provenance,
        IBackendProvider provider,
        JobTrackingService jobTracker) => new()
    {
        JobId = job.Id,
        QueuedAt = job.QueuedAt,
        InvocationStartedAt = jobTracker.GetJob(job.Id)?.StartedAt,
        CapabilitySlug = capabilitySlug,
        Parameters = parameters,
        IdempotencyKey = idempotencyKey,
        Provenance = provenance,
        ProgressCallback = provider is IPluginProvider { SupportsProgress: true }
            ? frac => jobTracker.UpdateProgress(job.Id, frac)
            : null,
    };
    private static IResult Error(int statusCode, string error, string message) =>
        Results.Json(new ErrorResponse { Error = error, Message = message }, statusCode: statusCode);

    /// <summary>503 for a provider that is not running; a platform-unsupported one says so and why, since starting it cannot help.</summary>
    internal static IResult NotRunning(IBackendProvider provider, BackendStatus status, string message) =>
        status == BackendStatus.Unsupported
            ? Error(503, PlatformSupport.UnsupportedCode,
                provider.StatusDetail ?? $"Backend '{provider.Name}' is not supported on {PlatformSupport.PlatformName}")
            : Error(503, "provider_not_running", message);

    /// <summary>
    /// 503 <c>provider_not_running</c> for a remote node's provider (design 3.3), with the node, and the reason when the
    /// node or runtime is unavailable. No auto-start: <c>/control/start/{slug}?nodeId=</c> starts a managed runtime.
    /// </summary>
    private static IResult NotRunningOnNode(RemoteNodeProvider provider, string slug, BackendStatus status)
    {
        var (_, reason) = provider.Availability();
        return Results.Json(new
        {
            error = "provider_not_running",
            message = $"'{slug}' on node '{provider.NodeId}' is {status}. Start via POST /control/start/{slug}?nodeId={provider.NodeId}",
            nodeId = provider.NodeId,
            status = status.ToString(),
            reason,
        }, statusCode: 503);
    }

    private static double? EstimateJobCost(JobRecord job, CapabilityRegistry registry, INodeRegistry? nodes)
    {
        // A job a remote node ran is costed from that node's GPU (design 3.2), never node zero's.
        if (nodes is not null && PlacementParser.IsRemote(job.NodeId, nodes))
            return EstimateRemoteJobCost(job, registry, nodes);

        var entry = registry.Get(job.CapabilitySlug);
        ProviderConfig? providerConfig = null;
        entry?.Config.Providers.TryGetValue(job.ProviderName, out providerConfig);

        // Check for fixed costPerJob in provider config (for cloud APIs like Suno)
        if (providerConfig?.Extra != null &&
            providerConfig.Extra.TryGetValue("costPerJob", out var costVal) && costVal != null)
        {
            if (costVal is JsonElement je && je.ValueKind == JsonValueKind.Number)
                return je.GetDouble();
            if (double.TryParse(costVal.ToString(), out var parsed))
                return parsed;
        }

        // For local GPU providers: estimate from power draw × duration
        if (job.DurationMs is not > 0 || _hardwareMonitor == null || _config == null)
            return null;

        var snapshot = _hardwareMonitor.GetSnapshot();
        if (snapshot?.Gpus == null || snapshot.Gpus.Count == 0)
            return null;

        var gpu = snapshot.Gpus[0];
        if (gpu.PowerWatts <= 0) return null;

        var hours = job.DurationMs.Value / 3_600_000.0;
        var kwh = (gpu.PowerWatts / 1000.0) * hours;
        return Math.Round(kwh * _config.ElectricityRatePerKwh, 6);
    }

    /// <summary>
    /// A remote node's job (design 3.2): the power of the GPU its runtime runs on (<c>cuda:N</c>, <c>rocm:N</c>,
    /// <c>xpu:N</c> is GPU N of the node's last hardware report) times the duration. A CPU runtime, an unknown
    /// accelerator or a node with no report has no estimate; a fixed per-job cost from node zero's config never applies.
    /// </summary>
    private static double? EstimateRemoteJobCost(JobRecord job, CapabilityRegistry registry, INodeRegistry nodes)
        => _config is null ? null : RemoteJobCost(job, registry, nodes, _config.ElectricityRatePerKwh);

    internal static double? RemoteJobCost(JobRecord job, CapabilityRegistry registry, INodeRegistry nodes, double ratePerKwh)
    {
        if (job.DurationMs is not > 0 || job.NodeId is not { } nodeId) return null;
        var accelerator = registry.Get(job.CapabilitySlug)?.NodeProviders
            .Where(pair => pair.Key.NodeId == nodeId && pair.Value is RemoteNodeProvider)
            .Select(pair => (RemoteNodeProvider)pair.Value)
            .OrderByDescending(provider => provider.Name == job.ProviderName)
            .Select(provider => provider.Accelerator)
            .FirstOrDefault();
        if (GpuIndex(accelerator) is not { } index) return null;
        var gpu = nodes.Find(nodeId)?.Report?.Hardware?.Gpus.FirstOrDefault(candidate => candidate.Index == index);
        if (gpu is null || gpu.PowerWatts <= 0) return null;
        var hours = job.DurationMs.Value / 3_600_000.0;
        return Math.Round(gpu.PowerWatts / 1000.0 * hours * ratePerKwh, 6);
    }

    /// <summary>The GPU index of an accelerator id (<c>cuda:1</c> is 1), or null for <c>cpu</c>, <c>mps</c> and anything else.</summary>
    internal static int? GpuIndex(string? accelerator)
    {
        if (accelerator is null) return null;
        var colon = accelerator.IndexOf(':');
        if (colon <= 0 || accelerator[..colon] is not ("cuda" or "rocm" or "xpu")) return null;
        return int.TryParse(accelerator[(colon + 1)..], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var index) ? index : null;
    }
}
