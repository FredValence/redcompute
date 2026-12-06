using System.Net;
using System.Text;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// Characterization of <c>POST /{slug}/generate</c> as it is, written before its execution moved out of the route
/// lambda into <c>ICapabilityInvoker</c>. Each test pins an observable behaviour, the odd ones included (the
/// proxy ignores <c>?async</c>, a proxy call survives <c>DELETE /jobs/{id}</c>, an exception can leave a job
/// <c>Running</c>, <c>X-*</c> headers reach the backend, the log carries an excerpt of the text). They run on the
/// code before the extraction and must pass unchanged after it. Never edit one to make a change pass.
/// The tests write job outputs into the harness's own folder (<see cref="GenerateHarness.OutputFolder"/>), never the
/// data root.
/// </summary>
public sealed class GenerateCharacterizationTests
{
    private static readonly byte[] Wav = FakeBackend.DefaultBody;

    // ---- Proxy branch -------------------------------------------------------------------------------------

    [Fact]
    public async Task Proxy_posts_the_transformed_body_to_the_backend_and_returns_its_bytes()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var response = await h.PostAsync("/tts/generate", """{"text":"hello there","voice":"Serena"}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(Wav, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(Wav.Length, response.Content.Headers.ContentLength);
        var jobId = Guid.Parse(response.Headers.GetValues("X-Job-Id").Single());

        var seen = Assert.Single(h.Backend.Requests);
        Assert.Equal("POST", seen.Method);
        Assert.Equal("/synthesize/wav", seen.Path);
        using var sent = JsonDocument.Parse(seen.BodyText);
        Assert.Equal("hello there", sent.RootElement.GetProperty("text").GetString());
        Assert.Equal("Serena", sent.RootElement.GetProperty("speaker").GetString());
        Assert.False(sent.RootElement.TryGetProperty("voice", out _));

        // The job records the body as received (before the transform), the output on disk and the type.
        var job = h.Jobs.GetJob(jobId)!;
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("tts", job.CapabilitySlug);
        Assert.Equal("fake-proxy", job.ProviderName);
        Assert.Equal("""{"text":"hello there","voice":"Serena"}""", job.InputJson);
        Assert.Equal("audio/wav", job.OutputContentType);
        Assert.Equal(Wav.Length, job.OutputSizeBytes);
        Assert.EndsWith(".wav", job.OutputLocation);
        Assert.Equal(Wav, await File.ReadAllBytesAsync(job.OutputLocation!));
        Assert.Equal(0, h.Proxy.ExecuteCalls);
    }

    [Fact]
    public async Task Proxy_ignores_the_async_flag_and_answers_with_the_audio()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var query = await h.PostAsync("/tts/generate?async=true", """{"text":"one"}""");
        using var header = await h.PostAsync("/tts/generate", """{"text":"two"}""", r => r.Headers.Add("X-Async", "true"));

        Assert.Equal(HttpStatusCode.OK, query.StatusCode);
        Assert.Equal(Wav, await query.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, header.StatusCode);
        Assert.Equal(Wav, await header.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Proxy_forwards_the_x_headers_of_the_request_and_nothing_else()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var response = await h.PostAsync("/tts/generate", """{"text":"headers"}""", r =>
        {
            r.Headers.Add("X-Trace-Probe", "probe-1");
            r.Headers.Add("X-Job-Name", "named by header");
            r.Headers.Add("X-Idempotency-Key", "key-headers");
            r.Headers.Add("Accept-Language", "fr");
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var headers = Assert.Single(h.Backend.Requests).Headers;
        Assert.Equal("probe-1", Assert.Single(headers["X-Trace-Probe"]));
        Assert.Equal("named by header", Assert.Single(headers["X-Job-Name"]));
        Assert.Equal("key-headers", Assert.Single(headers["X-Idempotency-Key"]));
        Assert.Equal("generate characterization test", Assert.Single(headers["X-System-Reason"]));
        Assert.False(headers.ContainsKey("Accept-Language"));
    }

    [Fact]
    public async Task Proxy_backend_error_is_a_502_whose_message_carries_the_backend_body_and_fails_the_job()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Backend.Handler = async ctx =>
        {
            ctx.Response.StatusCode = 500;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("backend-body-secret"));
        };

        using var response = await h.PostAsync("/tts/generate", """{"text":"boom"}""");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("backend_unavailable", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("Backend connection failed: Backend returned 500: backend-body-secret",
            body.RootElement.GetProperty("message").GetString());
        var job = await h.WaitForJobAsync("tts");
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("Backend returned 500: backend-body-secret", job.ErrorMessage);
        Assert.Contains("HttpRequestException", job.ErrorDetails);
    }

    [Fact]
    public async Task Proxy_prepare_failure_is_a_422_and_fails_the_job()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Proxy.Prepare = _ => "voice could not be loaded";

        using var response = await h.PostAsync("/tts/generate", """{"text":"x","voice":"Nobody"}""");

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("prepare_failed", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("voice could not be loaded", body.RootElement.GetProperty("message").GetString());
        Assert.Empty(h.Backend.Requests);
        var job = await h.WaitForJobAsync("tts");
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("voice could not be loaded", job.ErrorMessage);
    }

    [Fact]
    public async Task Proxy_an_exception_outside_the_http_handlers_leaves_the_job_running()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Proxy.ThrowOnPrepare = true;

        using var response = await h.PostAsync("/tts/generate", """{"text":"x"}""");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var job = await h.WaitForJobAsync("tts");
        Assert.Equal(JobStatus.Running, job.Status);
        await Task.Delay(200);
        Assert.Equal(JobStatus.Running, h.Jobs.GetJob(job.Id)!.Status);
    }

    [Fact]
    public async Task Proxy_cannot_be_cancelled_through_the_job_the_backend_call_runs_on()
    {
        await using var h = await GenerateHarness.StartAsync();
        var release = new TaskCompletionSource();
        var backendAborted = false;
        h.Backend.Handler = async ctx =>
        {
            ctx.RequestAborted.Register(() => backendAborted = true);
            await release.Task;
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(Wav);
        };

        var pending = h.PostAsync("/tts/generate", """{"text":"slow"}""");
        var running = await h.WaitForJobAsync("tts", j => j.Status == JobStatus.Running);
        await WaitUntilAsync(() => h.Backend.Requests.Count == 1);

        // What DELETE /jobs/{id} does once its access check passed.
        h.Jobs.MarkCancelled(running.Id);
        await Task.Delay(300);
        Assert.False(backendAborted, "the proxy call must not be told to stop");
        Assert.False(pending.IsCompleted);

        release.SetResult();
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Wav, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(JobStatus.Cancelled, h.Jobs.GetJob(running.Id)!.Status);
    }

    [Fact]
    public async Task Proxy_caller_hanging_up_marks_the_job_cancelled()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Backend.Handler = ctx => Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        using var cts = new CancellationTokenSource();

        var pending = h.PostAsync("/tts/generate", """{"text":"hang up"}""", ct: cts.Token);
        await h.WaitForJobAsync("tts", j => j.Status == JobStatus.Running);
        await WaitUntilAsync(() => h.Backend.Requests.Count == 1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        var job = await h.WaitForJobAsync("tts", j => j.Status == JobStatus.Cancelled);
        Assert.Equal(JobStatus.Cancelled, job.Status);
    }

    // ---- Synchronous branch -------------------------------------------------------------------------------

    [Fact]
    public async Task Sync_stream_result_is_saved_and_returned_with_the_job_and_result_headers()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult
        {
            Success = true,
            OutputStream = new MemoryStream(Encoding.ASCII.GetBytes("PNG-bytes")),
            ContentType = "image/png",
            ResultJson = """{"images":1}""",
        });

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"a leaf","name":"leafy","rationale":"because"}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("""{"images":1}""", response.Headers.GetValues("X-Result-Json").Single());
        Assert.Equal("PNG-bytes", await response.Content.ReadAsStringAsync());
        var jobId = Guid.Parse(response.Headers.GetValues("X-Job-Id").Single());
        var job = h.Jobs.GetJob(jobId)!;
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("leafy", job.Name);
        Assert.Equal("because", job.Rationale);
        Assert.Equal("""{"images":1}""", job.ResultJson);
        Assert.Equal("image/png", job.OutputContentType);
        Assert.EndsWith(".png", job.OutputLocation);
        Assert.Equal("PNG-bytes", await File.ReadAllTextAsync(job.OutputLocation!));
        // name and rationale are taken out of the parameters the provider sees.
        var request = Assert.Single(h.Scripted.Requests);
        Assert.Equal(["prompt"], request.Parameters.Keys);
        Assert.Equal(jobId, request.JobId);
        Assert.Equal("image-gen", request.CapabilitySlug);
    }

    [Fact]
    public async Task Sync_json_result_is_returned_as_json_and_stored_on_the_job_without_a_file()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult { Success = true, ResultJson = """{"answer":42}""" });

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"answer":42}""", await response.Content.ReadAsStringAsync());
        var jobId = Guid.Parse(response.Headers.GetValues("X-Job-Id").Single());
        var job = h.Jobs.GetJob(jobId)!;
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("""{"answer":42}""", job.ResultJson);
        Assert.Null(job.OutputLocation);
    }

    [Fact]
    public async Task Sync_result_json_that_is_not_json_is_still_sent_as_application_json_text()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult { Success = true, ResultJson = "not json {" });

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("not json {", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sync_failed_result_uses_the_providers_error_code_and_status()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult
        {
            Success = false, ErrorCode = "quota_exceeded", ErrorStatusCode = 429, ErrorMessage = "slow down", ResultJson = """{"retryAfter":5}""",
        });

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("quota_exceeded", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("slow down", body.RootElement.GetProperty("message").GetString());
        var job = await h.WaitForJobAsync("image-gen");
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("slow down", job.ErrorMessage);
        Assert.Equal("""{"retryAfter":5}""", job.ResultJson);
    }

    [Fact]
    public async Task Sync_null_result_is_a_500_generation_failed()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(null);

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("generation_failed", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("Generation failed", body.RootElement.GetProperty("message").GetString());
        Assert.Equal(JobStatus.Failed, (await h.WaitForJobAsync("image-gen")).Status);
    }

    [Fact]
    public async Task Sync_exception_is_a_500_with_its_message_logged_and_stored()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => throw new InvalidOperationException("kaput");

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("generation_failed", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("kaput", body.RootElement.GetProperty("message").GetString());
        var job = await h.WaitForJobAsync("image-gen");
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal("kaput", job.ErrorMessage);
        Assert.Contains("InvalidOperationException", job.ErrorDetails);
        Assert.Contains(h.Log, e => e.JobId == job.Id && e.Message == $"[image-gen] Job {job.Id} failed: kaput");
    }

    [Fact]
    public async Task Sync_http_request_exception_is_a_502_and_is_not_logged()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => throw new HttpRequestException("connection refused");

        using var response = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("backend_unavailable", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("Backend connection failed: connection refused", body.RootElement.GetProperty("message").GetString());
        var job = await h.WaitForJobAsync("image-gen");
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.DoesNotContain(h.Log, e => e.Message.Contains("failed"));
    }

    [Fact]
    public async Task Sync_job_cancelled_while_running_is_a_409_with_the_job_id()
    {
        await using var h = await GenerateHarness.StartAsync();
        var started = new TaskCompletionSource();
        h.Scripted.Script = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };

        var pending = h.PostAsync("/image-gen/generate", """{"prompt":"p"}""");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Running);
        h.Jobs.MarkCancelled(job.Id);
        using var response = await pending;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(job.Id.ToString(), response.Headers.GetValues("X-Job-Id").Single());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("job_cancelled", body.RootElement.GetProperty("error").GetString());
        Assert.Equal($"Job {job.Id} was cancelled", body.RootElement.GetProperty("message").GetString());
        Assert.Equal(JobStatus.Cancelled, h.Jobs.GetJob(job.Id)!.Status);
    }

    [Fact]
    public async Task Sync_caller_hanging_up_cancels_the_provider_and_the_job()
    {
        await using var h = await GenerateHarness.StartAsync();
        var started = new TaskCompletionSource();
        var providerCancelled = new TaskCompletionSource();
        h.Scripted.Script = async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { providerCancelled.TrySetResult(); throw; }
            return null;
        };
        using var cts = new CancellationTokenSource();

        var pending = h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", ct: cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        await providerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Cancelled);
        Assert.Equal(JobStatus.Cancelled, job.Status);
    }

    [Fact]
    public async Task Sync_logs_an_excerpt_of_the_text_and_the_completion_size()
    {
        await using var h = await GenerateHarness.StartAsync();
        var longText = new string('a', 59) + "bcdef";

        using var response = await h.PostAsync("/tts/generate", $$"""{"text":"{{longText}}"}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jobId = Guid.Parse(response.Headers.GetValues("X-Job-Id").Single());
        // The first 60 characters of text (or prompt) go to the log, which RedCompute stores and streams on.
        Assert.Contains(h.Log, e => e.JobId == jobId && e.Message == $"[tts] Job {jobId} started: \"{longText[..60]}...\"");
        Assert.Contains(h.Log, e => e.JobId == jobId && e.Message == $"[tts] Job {jobId} completed (0KB)");
    }

    // ---- Asynchronous branch ------------------------------------------------------------------------------

    [Theory]
    [InlineData("query")]
    [InlineData("header")]
    public async Task Async_answers_202_at_once_and_the_job_completes_afterwards(string how)
    {
        await using var h = await GenerateHarness.StartAsync();
        var release = new TaskCompletionSource();
        h.Scripted.Script = async (_, _) =>
        {
            await release.Task;
            return new JobResult { Success = true, ResultJson = """{"late":true}""" };
        };

        using var response = how == "query"
            ? await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""")
            : await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", r => r.Headers.Add("X-Async", "true"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("running", body.RootElement.GetProperty("status").GetString());
        var jobId = body.RootElement.GetProperty("jobId").GetGuid();
        Assert.Equal(JobStatus.Running, h.Jobs.GetJob(jobId)!.Status);

        release.SetResult();
        var job = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Completed);
        Assert.Equal(jobId, job.Id);
        Assert.Equal("""{"late":true}""", job.ResultJson);
    }

    [Fact]
    public async Task Async_stream_result_is_saved_to_the_job_output()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult
        {
            Success = true, OutputStream = new MemoryStream(Encoding.ASCII.GetBytes("async-bytes")), ContentType = "audio/wav",
        });

        using var response = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var job = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Completed);
        Assert.EndsWith(".wav", job.OutputLocation);
        Assert.Equal("async-bytes", await File.ReadAllTextAsync(job.OutputLocation!));
    }

    [Fact]
    public async Task Async_failure_and_exception_fail_the_job_and_log_the_message()
    {
        await using var h = await GenerateHarness.StartAsync();
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult { Success = false, ErrorMessage = "no luck" });
        using var failed = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""");
        var first = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Failed);
        Assert.Equal("no luck", first.ErrorMessage);
        Assert.Contains(h.Log, e => e.Message == $"[image-gen] Job {first.Id} failed: no luck");

        h.Scripted.Script = (_, _) => throw new InvalidOperationException("async kaput");
        using var thrown = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p2"}""");
        var second = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Failed && j.Id != first.Id);
        Assert.Equal("async kaput", second.ErrorMessage);
        Assert.Contains("InvalidOperationException", second.ErrorDetails);
        Assert.Contains(h.Log, e => e.Message == $"[image-gen] Job {second.Id} failed: async kaput");
    }

    [Fact]
    public async Task Async_job_is_cancelled_through_the_job_only()
    {
        await using var h = await GenerateHarness.StartAsync();
        var started = new TaskCompletionSource();
        var providerCancelled = new TaskCompletionSource();
        h.Scripted.Script = async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { providerCancelled.TrySetResult(); throw; }
            return null;
        };

        using var response = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Running);
        // The 202 came back, so hanging up changes nothing; only cancelling the job stops the invocation.
        await Task.Delay(100);
        Assert.False(providerCancelled.Task.IsCompleted);

        h.Jobs.MarkCancelled(job.Id);
        await providerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobStatus.Cancelled, h.Jobs.GetJob(job.Id)!.Status);
    }

    // ---- Lifecycle events --------------------------------------------------------------------------------

    [Fact]
    public async Task A_call_that_names_a_parent_job_starts_as_a_rerun_and_any_other_as_a_start()
    {
        await using var h = await GenerateHarness.StartAsync();
        var parent = Guid.NewGuid();
        string Provenance(string? parentJobId) => new JobProvenance(
            JobProvenance.CurrentSchemaVersion,
            new JobOrigin("test", new JobAppReference("app", "characterization", null, "Characterization"),
                new JobEntrypoint("http", "/image-gen/generate", "POST")),
            new JobActor("app", "Characterization", Id: "characterization"),
            new JobBeneficiary("system", Reason: "rerun characterization"),
            [], new JobTrace(ParentJobId: parentJobId), JobProvenanceAssurance.Asserted, DateTimeOffset.UtcNow).ToJson();

        using var rerun = await h.PostAsync("/image-gen/generate", """{"prompt":"again"}""",
            r => r.Headers.Add("X-Compute-Provenance", Provenance(parent.ToString())));
        using var first = await h.PostAsync("/image-gen/generate", """{"prompt":"first"}""",
            r => r.Headers.Add("X-Compute-Provenance", Provenance(null)));

        Assert.Equal(HttpStatusCode.OK, rerun.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var rerunJob = Guid.Parse(rerun.Headers.GetValues("X-Job-Id").Single());
        var firstJob = Guid.Parse(first.Headers.GetValues("X-Job-Id").Single());
        var rerunKinds = h.Jobs.GetJobEvents(rerunJob).Select(e => e.Kind).ToList();
        var firstKinds = h.Jobs.GetJobEvents(firstJob).Select(e => e.Kind).ToList();
        Assert.Contains(JobEventKind.Rerun, rerunKinds);
        Assert.DoesNotContain(JobEventKind.Started, rerunKinds);
        Assert.Contains(JobEventKind.Started, firstKinds);
        Assert.DoesNotContain(JobEventKind.Rerun, firstKinds);
    }

    // ---- Idempotency --------------------------------------------------------------------------------------

    [Fact]
    public async Task Idempotent_repeat_of_a_finished_job_is_a_200_that_does_not_run_again()
    {
        await using var h = await GenerateHarness.StartAsync();
        void Key(HttpRequestMessage r) => r.Headers.Add("X-Idempotency-Key", "same-key");

        using var first = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", Key);
        var jobId = Guid.Parse(first.Headers.GetValues("X-Job-Id").Single());
        using var second = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", Key);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(jobId, body.RootElement.GetProperty("jobId").GetGuid());
        Assert.Equal("Completed", body.RootElement.GetProperty("status").GetString());
        Assert.True(body.RootElement.GetProperty("idempotentReuse").GetBoolean());
        Assert.Single(h.Scripted.Requests);
    }

    [Fact]
    public async Task Idempotent_repeat_of_a_running_job_is_a_202()
    {
        await using var h = await GenerateHarness.StartAsync();
        var release = new TaskCompletionSource();
        h.Scripted.Script = async (_, _) =>
        {
            await release.Task;
            return new JobResult { Success = true, ResultJson = "{}" };
        };
        void Key(HttpRequestMessage r) => r.Headers.Add("X-Idempotency-Key", "running-key");

        using var first = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""", Key);
        var jobId = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetGuid();
        using var second = await h.PostAsync("/image-gen/generate?async=true", """{"prompt":"p"}""", Key);

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(jobId, body.RootElement.GetProperty("jobId").GetGuid());
        Assert.Equal("Running", body.RootElement.GetProperty("status").GetString());
        Assert.True(body.RootElement.GetProperty("idempotentReuse").GetBoolean());
        release.SetResult();
        await h.WaitForJobAsync("image-gen", j => j.Status == JobStatus.Completed);
        Assert.Single(h.Scripted.Requests);
    }

    [Fact]
    public async Task Idempotency_key_reused_with_another_body_is_a_409_naming_the_existing_job()
    {
        await using var h = await GenerateHarness.StartAsync();
        void Key(HttpRequestMessage r) => r.Headers.Add("X-Idempotency-Key", "conflict-key");

        using var first = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", Key);
        var jobId = Guid.Parse(first.Headers.GetValues("X-Job-Id").Single());
        using var second = await h.PostAsync("/image-gen/generate", """{"prompt":"different"}""", Key);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal("idempotency_conflict", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(jobId, body.RootElement.GetProperty("existingJobId").GetGuid());
        Assert.Single(h.Scripted.Requests);
    }

    // ---- Validation and refusals --------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"voice":"Serena"}""")]
    [InlineData("""{"text":"   "}""")]
    [InlineData("""{"text":null}""")]
    public async Task Missing_required_parameter_is_a_422_with_the_field_and_creates_no_job(string body)
    {
        await using var h = await GenerateHarness.StartAsync();

        using var response = await h.PostAsync("/tts/generate", body);

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("validation_failed", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("One or more parameters are invalid", doc.RootElement.GetProperty("message").GetString());
        Assert.Equal("required", doc.RootElement.GetProperty("fields").GetProperty("text").GetString());
        Assert.Empty(h.AllJobs());
        Assert.Empty(h.Backend.Requests);
    }

    [Fact]
    public async Task Provider_custom_validation_errors_join_the_422()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var response = await h.PostAsync("/tts/generate", """{"text":"forbidden"}""");

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("custom rejection", doc.RootElement.GetProperty("fields").GetProperty("text").GetString());
        Assert.Empty(h.AllJobs());
    }

    [Fact]
    public async Task Validation_is_answered_before_provenance_and_provenance_before_any_job()
    {
        await using var h = await GenerateHarness.StartAsync();
        var noReason = new HttpClient { BaseAddress = h.Client.BaseAddress };

        using var invalidBody = await noReason.PostAsync("/image-gen/generate",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal((HttpStatusCode)422, invalidBody.StatusCode);
        using var validation = JsonDocument.Parse(await invalidBody.Content.ReadAsStringAsync());
        Assert.Equal("validation_failed", validation.RootElement.GetProperty("error").GetString());

        using var noProvenance = await noReason.PostAsync("/image-gen/generate",
            new StringContent("""{"prompt":"p"}""", Encoding.UTF8, "application/json"));
        Assert.Equal((HttpStatusCode)422, noProvenance.StatusCode);
        using var provenance = JsonDocument.Parse(await noProvenance.Content.ReadAsStringAsync());
        Assert.Equal("invalid_provenance", provenance.RootElement.GetProperty("error").GetString());
        Assert.Empty(h.AllJobs());
        Assert.Empty(h.Scripted.Requests);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_a_400()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var response = await h.PostAsync("/image-gen/generate", "{not json");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_json", doc.RootElement.GetProperty("error").GetString());
        Assert.Empty(h.AllJobs());
    }

    [Fact]
    public async Task Provider_in_the_body_or_the_header_selects_it_and_is_not_passed_on()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var body = await h.PostAsync("/image-gen/generate", """{"prompt":"p","provider":"scripted"}""");
        using var header = await h.PostAsync("/image-gen/generate", """{"prompt":"q"}""", r => r.Headers.Add("X-Provider", "scripted"));
        using var unknown = await h.PostAsync("/image-gen/generate", """{"prompt":"r","provider":"nope"}""");

        Assert.Equal(HttpStatusCode.OK, body.StatusCode);
        Assert.Equal(HttpStatusCode.OK, header.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.All(h.Scripted.Requests, r => Assert.Equal(["prompt"], r.Parameters.Keys));
        Assert.Equal(2, h.Scripted.Requests.Count);
    }

    [Fact]
    public async Task Job_name_comes_from_the_body_before_the_header()
    {
        await using var h = await GenerateHarness.StartAsync();

        using var fromHeader = await h.PostAsync("/image-gen/generate", """{"prompt":"p"}""", r =>
        {
            r.Headers.Add("X-Job-Name", "header name");
            r.Headers.Add("X-Job-Rationale", "header why");
        });
        var a = h.Jobs.GetJob(Guid.Parse(fromHeader.Headers.GetValues("X-Job-Id").Single()))!;
        using var both = await h.PostAsync("/image-gen/generate", """{"prompt":"q","name":"body name"}""", r => r.Headers.Add("X-Job-Name", "header name"));
        var b = h.Jobs.GetJob(Guid.Parse(both.Headers.GetValues("X-Job-Id").Single()))!;

        Assert.Equal(("header name", "header why"), (a.Name, a.Rationale));
        Assert.Equal("body name", b.Name);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(10);
        }
    }
}
