using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// The ephemeral mode of <see cref="ICapabilityInvoker"/>: <c>stt</c> and <c>tts</c> called for an open voice session
/// (real <see cref="VoiceSessionCoordinator"/>), against a fake backend over a real job database. What it must not
/// leave behind is searched for in every byte the call could have written: the job database with its journal, the output
/// folder, the log, the job events, and the answers of failed calls.
/// </summary>
public sealed class EphemeralInvokerTests
{
    private const string TextCanary = "CANARY-TEXT-4c1d9e7a-never-persist";
    private const string AudioCanary = "CANARY-AUDIO-8b2f6d03-never-persist";
    private const string TranscriptCanary = "CANARY-TRANSCRIPT-5e0a77c1-never-persist";
    private const string BackendErrorCanary = "CANARY-BACKENDERR-91ac3f42-never-persist";

    // ---- who may call -------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_stt_and_tts_can_be_called_ephemerally()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();

        var result = await kit.Invoker.InvokeEphemeralAsync(new EphemeralInvocation
        {
            CapabilitySlug = "image-gen",
            ProviderName = "scripted",
            Authorization = session.Token,
            Parameters = new Dictionary<string, object?> { ["prompt"] = "a leaf" },
        }, CancellationToken.None);

        Assert.Equal(EphemeralErrorCodes.CapabilityNotAllowed, result.ErrorCode);
        Assert.Empty(kit.Harness.Scripted.Requests);
        Assert.Empty(kit.Harness.AllJobs());
    }

    [Fact]
    public async Task A_call_needs_the_authorization_RedCompute_issued_for_a_session_that_is_still_open()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        Assert.NotNull(session.Token);

        var none = await kit.TtsAsync(null, "x");
        var forged = await kit.TtsAsync(new ForgedAuthorization(), "x");

        Assert.Equal(EphemeralErrorCodes.SessionNotAuthorized, none.ErrorCode);
        Assert.Equal(EphemeralErrorCodes.SessionNotAuthorized, forged.ErrorCode);
        Assert.Empty(kit.Harness.Backend.Requests);
        Assert.Empty(kit.Harness.AllJobs());
        // The real one works, and it is the same object the provider was given at creation.
        Assert.True((await kit.TtsAsync(session.Token, "x")).Success);
    }

    [Fact]
    public async Task One_sessions_authorization_does_not_open_another_session_and_a_closed_ones_opens_nothing()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var one = await kit.OpenAsync();
        var two = await kit.OpenAsync();
        Assert.NotSame(one.Token, two.Token);

        await kit.CloseAsync(one);

        Assert.Equal(EphemeralErrorCodes.SessionNotAuthorized, (await kit.TtsAsync(one.Token, "late")).ErrorCode);
        Assert.True((await kit.TtsAsync(two.Token, "still open")).Success);
        Assert.Single(kit.Harness.Backend.Requests);
    }

    [Fact]
    public async Task The_coordinator_gives_the_provider_an_authorization_when_it_creates_the_session()
    {
        await using var kit = await EphemeralKit.StartAsync();

        await kit.OpenAsync();

        Assert.NotNull(kit.Provider.LastRequest!.CallAuthorization);
    }

    [Fact]
    public async Task A_session_that_ends_just_after_authorization_leaves_no_trace_running()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        // The session closes while the call is being admitted: after Authorize said yes, before the trace exists.
        kit.Harness.Proxy.OnGetStatus = () => kit.CloseAsync(session).GetAwaiter().GetResult();

        var result = await kit.TtsAsync(session.Token, "racing");

        Assert.Equal(EphemeralErrorCodes.Cancelled, result.ErrorCode);
        Assert.Empty(kit.Harness.Backend.Requests);
        Assert.Empty(kit.Harness.AllJobs());
    }

    [Fact]
    public async Task A_closed_session_can_no_longer_call()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        Assert.True((await kit.TtsAsync(session.Token, "before")).Success);

        await kit.CloseAsync(session);

        Assert.Equal(EphemeralErrorCodes.SessionNotAuthorized, (await kit.TtsAsync(session.Token, "after")).ErrorCode);
        Assert.Single(kit.Harness.Backend.Requests);
    }

    [Fact]
    public async Task A_voice_provider_can_call_while_its_session_is_still_connecting()
    {
        await using var kit = await EphemeralKit.StartAsync();
        EphemeralResult? warmUp = null;
        kit.Provider.OnCreate = async request =>
            warmUp = await kit.TtsAsync(request.CallAuthorization, "warm up");

        await kit.OpenAsync();

        Assert.True(warmUp!.Success, warmUp.ErrorCode);
    }

    [Fact]
    public async Task The_provider_is_named_exactly_and_never_replaced_by_another()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();

        var unknown = await kit.TtsAsync(session.Token, "x", provider: "no-such-provider");
        var blank = await kit.TtsAsync(session.Token, "x", provider: "");

        Assert.Equal(EphemeralErrorCodes.ProviderNotFound, unknown.ErrorCode);
        Assert.Equal(EphemeralErrorCodes.ProviderNotFound, blank.ErrorCode);
        Assert.Empty(kit.Harness.Backend.Requests);
    }

    [Fact]
    public async Task A_voice_call_can_use_the_entity_slug_bound_to_a_legacy_runtime_name()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Registry.Get("tts")!.Config.Providers["fake-proxy"] = new()
        {
            Type = "Test",
            EntitySlug = "tts-local",
        };

        var result = await kit.TtsAsync(session.Token, "x", provider: "tts-local");

        Assert.True(result.Success, result.ErrorCode);
        Assert.Single(kit.Harness.Backend.Requests);
    }

    [Fact]
    public async Task A_stopped_backend_is_not_running_and_not_unsupported()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Proxy.Status = BackendStatus.Stopped;

        var result = await kit.TtsAsync(session.Token, "x");

        Assert.Equal(EphemeralErrorCodes.ProviderNotRunning, result.ErrorCode);
        Assert.Empty(kit.Harness.AllJobs());
    }

    [Fact]
    public async Task Invalid_parameters_are_refused_with_a_code_before_the_backend()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();

        var missing = await kit.Invoker.InvokeEphemeralAsync(new EphemeralInvocation
        {
            CapabilitySlug = "tts", ProviderName = "fake-proxy", Authorization = session.Token,
            Parameters = new Dictionary<string, object?> { ["voice"] = "Serena" },
        }, CancellationToken.None);

        Assert.Equal(EphemeralErrorCodes.ValidationFailed, missing.ErrorCode);
        Assert.Empty(kit.Harness.Backend.Requests);
    }

    // ---- what a call does ---------------------------------------------------------------------------------

    [Fact]
    public async Task Tts_returns_the_audio_through_the_proxy_without_forwarding_request_headers()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();

        var result = await kit.TtsAsync(session.Token, "hello there", voice: "Serena");

        Assert.True(result.Success, result.ErrorCode);
        Assert.Equal("audio/wav", result.ContentType);
        Assert.Equal(FakeBackend.DefaultBody, result.Data);
        Assert.Equal(FakeBackend.DefaultBody.Length, result.Metrics!.OutputBytes);
        Assert.True(result.Metrics.InputBytes > 0);
        var seen = Assert.Single(kit.Harness.Backend.Requests);
        Assert.Equal("/synthesize/wav", seen.Path);
        using var sent = JsonDocument.Parse(seen.BodyText);
        Assert.Equal("Serena", sent.RootElement.GetProperty("speaker").GetString());
        Assert.DoesNotContain(seen.Headers.Keys, key => key.StartsWith("X-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Stt_returns_the_backends_answer()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("""{"text":"bonjour"}"""));
        };

        var result = await kit.SttAsync(session.Token, Encoding.ASCII.GetBytes("pcm"));

        Assert.True(result.Success, result.ErrorCode);
        Assert.Equal("""{"text":"bonjour"}""", Encoding.UTF8.GetString(result.Data));
        Assert.Equal("/transcribe", Assert.Single(kit.Harness.Backend.Requests).Path);
    }

    [Fact]
    public async Task A_backend_error_is_a_code_and_never_its_text()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.Response.StatusCode = 500;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(BackendErrorCanary));
        };

        var result = await kit.TtsAsync(session.Token, TextCanary);

        Assert.Equal(EphemeralErrorCodes.BackendError, result.ErrorCode);
        Assert.Empty(result.Data);
        Assert.DoesNotContain(BackendErrorCanary, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task An_unreachable_backend_is_a_code_and_never_the_exceptions_message()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        await kit.Harness.Backend.DisposeAsync();

        var result = await kit.TtsAsync(session.Token, TextCanary);

        Assert.Equal(EphemeralErrorCodes.BackendUnavailable, result.ErrorCode);
        Assert.Empty(kit.Log);
    }

    [Fact]
    public async Task Prepare_failure_is_a_code_and_never_the_providers_message()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Proxy.Prepare = _ => $"cannot load voice {TextCanary}";

        var result = await kit.TtsAsync(session.Token, "x");

        Assert.Equal(EphemeralErrorCodes.PrepareFailed, result.ErrorCode);
        Assert.Empty(kit.Harness.Backend.Requests);
    }

    // ---- cancellation -------------------------------------------------------------------------------------

    [Fact]
    public async Task The_callers_token_cancels_the_call_and_the_backend_is_told()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        var backendSawAbort = new TaskCompletionSource();
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.RequestAborted.Register(() => backendSawAbort.TrySetResult());
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        };
        using var cts = new CancellationTokenSource();

        var pending = kit.TtsAsync(session.Token, "slow", ct: cts.Token);
        await WaitUntilAsync(() => kit.Harness.Backend.Requests.Count == 1);
        cts.Cancel();

        Assert.Equal(EphemeralErrorCodes.Cancelled, (await pending).ErrorCode);
        await backendSawAbort.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Closing_the_session_cancels_the_calls_it_has_in_flight()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Backend.Handler = ctx => Task.Delay(Timeout.Infinite, ctx.RequestAborted);

        var pending = kit.TtsAsync(session.Token, "slow");
        await WaitUntilAsync(() => kit.Harness.Backend.Requests.Count == 1);
        await kit.CloseAsync(session);

        Assert.Equal(EphemeralErrorCodes.Cancelled, (await pending).ErrorCode);
    }

    [Fact]
    public async Task A_call_cancelled_by_the_end_of_its_session_is_counted_in_the_trace_when_the_session_ends()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Backend.Handler = ctx => Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        var pending = kit.TtsAsync(session.Token, "slow");
        await WaitUntilAsync(() => kit.Harness.Backend.Requests.Count == 1);

        await kit.CloseAsync(session);

        // No waiting for the call here: the trace is final as soon as the session is over.
        var trace = kit.Harness.AllJobs().Single(j => j.CapabilitySlug == "tts");
        Assert.Equal(JobStatus.Completed, trace.Status);
        var result = JsonDocument.Parse(trace.ResultJson!).RootElement;
        Assert.Equal(1, result.GetProperty("calls").GetInt32());
        Assert.Equal(0, result.GetProperty("callsStillRunning").GetInt32());
        Assert.Equal(1, result.GetProperty("errors").GetProperty("cancelled").GetInt32());
        Assert.Equal(EphemeralErrorCodes.Cancelled, (await pending).ErrorCode);
    }

    [Fact]
    public async Task Ending_a_session_waits_a_moment_for_a_call_that_is_still_unwinding_so_the_trace_counts_it()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        // A call stuck in the provider's preparation, which does not observe cancellation, ends a little after the session.
        var gate = new TaskCompletionSource();
        kit.Harness.Proxy.PrepareGate = gate;
        var pending = kit.TtsAsync(session.Token, "stuck");
        await kit.Harness.Proxy.PrepareEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _ = Task.Run(async () => { await Task.Delay(300); gate.SetResult(); });

        await kit.CloseAsync(session);

        var trace = kit.Harness.AllJobs().Single(j => j.CapabilitySlug == "tts");
        var result = JsonDocument.Parse(trace.ResultJson!).RootElement;
        Assert.Equal(1, result.GetProperty("calls").GetInt32());
        Assert.Equal(0, result.GetProperty("callsStillRunning").GetInt32());
        Assert.Equal(EphemeralErrorCodes.Cancelled, (await pending).ErrorCode);
    }

    // ---- streaming ----------------------------------------------------------------------------------------

    [Fact]
    public async Task The_first_audio_block_reaches_the_caller_before_the_synthesis_ends()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        var first = Encoding.ASCII.GetBytes("FIRST-BLOCK");
        var second = Encoding.ASCII.GetBytes("-SECOND-BLOCK");
        var finishSynthesis = new TaskCompletionSource();
        var backendFinished = false;
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(first);
            await ctx.Response.Body.FlushAsync();
            await finishSynthesis.Task.WaitAsync(ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(second);
            backendFinished = true;
        };

        await using var stream = await kit.TtsStreamAsync(session.Token, "stream me");

        Assert.True(stream.Success, stream.ErrorCode);
        Assert.Equal("audio/wav", stream.ContentType);
        var buffer = new byte[64];
        var read = await stream.Body.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(first, buffer[..read]);
        Assert.False(backendFinished, "the first block must arrive while the synthesis is still running");

        finishSynthesis.SetResult();
        using var rest = new MemoryStream();
        await stream.Body.CopyToAsync(rest);
        Assert.Equal(second, rest.ToArray());
        var sent = JsonDocument.Parse(Assert.Single(kit.Harness.Backend.Requests).BodyText);
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task Letting_go_of_the_stream_cuts_the_synthesis_and_counts_a_cancelled_call()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        var backendSawAbort = new TaskCompletionSource();
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.RequestAborted.Register(() => backendSawAbort.TrySetResult());
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(new byte[] { 1, 2, 3 });
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        };

        var stream = await kit.TtsStreamAsync(session.Token, "cut me");
        Assert.Equal(3, await stream.Body.ReadAsync(new byte[16]));
        await stream.DisposeAsync();

        await backendSawAbort.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await kit.CloseAsync(session);
        var trace = await kit.TraceAsync("tts");
        Assert.Equal(1, trace.GetProperty("calls").GetInt32());
        Assert.Equal(1, trace.GetProperty("errors").GetProperty("cancelled").GetInt32());
    }

    [Fact]
    public async Task Closing_the_session_cuts_a_stream_that_is_being_read()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(new byte[] { 1 });
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
        };
        await using var stream = await kit.TtsStreamAsync(session.Token, "read me");
        Assert.Equal(1, await stream.Body.ReadAsync(new byte[16]));

        var pendingRead = stream.Body.ReadAsync(new byte[16]).AsTask();
        await Task.Delay(100);
        await kit.CloseAsync(session);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingRead.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stream_read_to_its_end_and_then_released_is_not_a_cancelled_call(bool readThePastTheLastByte)
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        var audio = Encoding.ASCII.GetBytes("12345");
        kit.Harness.Backend.Handler = async ctx =>
        {
            ctx.Response.ContentType = "audio/wav";
            ctx.Response.ContentLength = audio.Length;
            await ctx.Response.Body.WriteAsync(audio);
        };

        var stream = await kit.TtsStreamAsync(session.Token, "whole");
        var buffer = new byte[audio.Length];
        Assert.Equal(audio.Length, await stream.Body.ReadAsync(buffer));
        // A reader that knows the announced length can stop here; another reads on and meets the end.
        if (readThePastTheLastByte) Assert.Equal(0, await stream.Body.ReadAsync(new byte[8]));
        await stream.DisposeAsync();
        await kit.CloseAsync(session);

        var trace = await kit.TraceAsync("tts");
        Assert.Equal(1, trace.GetProperty("calls").GetInt32());
        Assert.Empty(trace.GetProperty("errors").EnumerateObject());
        Assert.Equal(audio.Length, trace.GetProperty("outputBytes").GetInt64());
    }

    [Fact]
    public async Task The_synchronous_read_of_a_stream_works_and_is_counted_like_the_asynchronous_one()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var session = await kit.OpenAsync();
        await using var stream = await kit.TtsStreamAsync(session.Token, "sync");

        using var all = new MemoryStream();
        var buffer = new byte[4];
        int read;
        while ((read = stream.Body.Read(buffer, 0, buffer.Length)) > 0) all.Write(buffer, 0, read);

        Assert.Equal(FakeBackend.DefaultBody, all.ToArray());
    }

    // ---- what is left -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_whole_session_of_calls_leaves_no_byte_of_text_or_audio_and_only_measures()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var h = kit.Harness;
        var events = new List<string>();
        h.Jobs.JobCreated += job => { lock (events) events.Add(JsonSerializer.Serialize(job)); };
        h.Jobs.JobUpdated += job => { lock (events) events.Add(JsonSerializer.Serialize(job)); };
        h.Jobs.JobEventAppended += evt => { lock (events) events.Add(JsonSerializer.Serialize(evt)); };
        h.Backend.Handler = async ctx =>
        {
            var body = (string)ctx.Items["BodyText"]!;
            if (ctx.Request.Path == "/transcribe")
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes($$"""{"text":"{{TranscriptCanary}}"}"""));
                return;
            }
            if (body.Contains("-err"))
            {
                ctx.Response.StatusCode = 500;
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes($"{BackendErrorCanary} echo {body}"));
                return;
            }
            if (body.Contains("-hang")) { await Task.Delay(Timeout.Infinite, ctx.RequestAborted); return; }
            if (body.Contains("-cut"))
            {
                ctx.Response.ContentType = "audio/wav";
                await ctx.Response.Body.WriteAsync(Encoding.ASCII.GetBytes("RIFF-part"));
                await ctx.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                return;
            }
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(FakeBackend.DefaultBody);
        };
        var session = await kit.OpenAsync();

        Assert.True((await kit.TtsAsync(session.Token, TextCanary + "-ok")).Success);
        Assert.Equal(EphemeralErrorCodes.BackendError, (await kit.TtsAsync(session.Token, TextCanary + "-err")).ErrorCode);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            Assert.Equal(EphemeralErrorCodes.Cancelled, (await kit.TtsAsync(session.Token, TextCanary + "-hang", ct: cts.Token)).ErrorCode);
        await using (var stream = await kit.TtsStreamAsync(session.Token, TextCanary + "-cut"))
            Assert.True(await stream.Body.ReadAsync(new byte[32]) > 0);
        await using (var stream = await kit.TtsStreamAsync(session.Token, TextCanary + "-whole"))
        {
            using var all = new MemoryStream();
            await stream.Body.CopyToAsync(all);
            Assert.Equal(FakeBackend.DefaultBody, all.ToArray());
        }
        Assert.True((await kit.SttAsync(session.Token, Encoding.ASCII.GetBytes(AudioCanary))).Success);

        // While the session is open its two traces are running jobs with no input and no result yet.
        var open = h.AllJobs().OrderBy(j => j.CapabilitySlug).ToList();
        Assert.Equal(["stt", "tts"], open.Select(j => j.CapabilitySlug));
        Assert.All(open, j =>
        {
            Assert.Equal(JobStatus.Running, j.Status);
            Assert.Equal("{}", j.InputJson);
            Assert.Contains("aggregate, no content", j.Name);
            Assert.Equal(session.Id, j.CreationProvenance!.Trace.CorrelationId);
        });

        await kit.CloseAsync(session);

        var done = h.AllJobs().OrderBy(j => j.CapabilitySlug).ToList();
        Assert.Equal(2, done.Count);
        Assert.All(done, j =>
        {
            Assert.Equal(JobStatus.Completed, j.Status);
            Assert.Equal("{}", j.InputJson);
            Assert.Null(j.OutputLocation);
        });
        var tts = JsonDocument.Parse(done.Single(j => j.CapabilitySlug == "tts").ResultJson!).RootElement;
        Assert.True(tts.GetProperty("ephemeral").GetBoolean());
        Assert.Equal("fake-proxy", tts.GetProperty("provider").GetString());
        Assert.Equal(5, tts.GetProperty("calls").GetInt32());
        Assert.Equal(1, tts.GetProperty("errors").GetProperty("backend_error").GetInt32());
        Assert.Equal(2, tts.GetProperty("errors").GetProperty("cancelled").GetInt32());
        Assert.True(tts.GetProperty("inputBytes").GetInt64() > 0);
        Assert.True(tts.GetProperty("outputBytes").GetInt64() > 0);
        var stt = JsonDocument.Parse(done.Single(j => j.CapabilitySlug == "stt").ResultJson!).RootElement;
        Assert.Equal(1, stt.GetProperty("calls").GetInt32());
        Assert.Empty(stt.GetProperty("errors").EnumerateObject());

        // The search: every byte on disk, the log, the job events, the cost and storage hooks.
        var canaries = Canaries();
        Assert.Empty(kit.Scan(canaries));
        Assert.Empty(kit.Log);
        Assert.Empty(Directory.EnumerateFileSystemEntries(kit.OutputFolder));
        Assert.DoesNotContain(events, e => canaries.Any(c => e.Contains(c.Text, StringComparison.Ordinal)));
        Assert.Empty(h.Log);
        Assert.Equal(0, kit.StoredOutputs);
        Assert.Equal(0, kit.CostRecords);
    }

    [Fact]
    public async Task The_search_finds_the_content_of_an_audited_call_so_an_empty_result_means_something()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var h = kit.Harness;

        // The audited route, with a provider that answers in JSON so no output file is written.
        using var response = await h.PostAsync("/image-gen/generate", $$"""{"prompt":"{{TextCanary}}"}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(h.Log, e => e.Message.Contains(TextCanary));

        var hits = kit.Scan(Canaries());
        Assert.Contains(hits, hit => hit.Canary == TextCanary && hit.File.EndsWith("jobs.db", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_sessions_keep_two_separate_traces()
    {
        await using var kit = await EphemeralKit.StartAsync();
        var one = await kit.OpenAsync();
        var two = await kit.OpenAsync();

        await kit.TtsAsync(one.Token, "a");
        await kit.TtsAsync(one.Token, "b");
        await kit.TtsAsync(two.Token, "c");
        await kit.CloseAsync(one);
        await kit.CloseAsync(two);

        var jobs = kit.Harness.AllJobs().Where(j => j.CapabilitySlug == "tts").ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Equal([1, 2], jobs.Select(j => JsonDocument.Parse(j.ResultJson!).RootElement.GetProperty("calls").GetInt32()).Order());
        Assert.Equal(new[] { one.Id, two.Id }.Order(), jobs.Select(j => j.CreationProvenance!.Trace.CorrelationId!).Order());
    }

    private static List<(string Canary, string Text)> Canaries() =>
    [
        (TextCanary, TextCanary),
        (AudioCanary, AudioCanary),
        (AudioCanary + " (base64)", Convert.ToBase64String(Encoding.ASCII.GetBytes(AudioCanary))),
        (TranscriptCanary, TranscriptCanary),
        (BackendErrorCanary, BackendErrorCanary),
    ];

    private static async Task WaitUntilAsync(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(10);
        }
    }

    // ---- kit ----------------------------------------------------------------------------------------------

    private sealed record OpenSession(string Id, JobProvenance Provenance, VoiceCallAuthorization Token);

    /// <summary>A plugin cannot make an authorization RedCompute recognizes, whatever it derives.</summary>
    private sealed class ForgedAuthorization : VoiceCallAuthorization;

    private sealed class EphemeralKit : IAsyncDisposable
    {
        private readonly List<string> _log = [];
        private int _stored, _costs;

        public GenerateHarness Harness { get; private set; } = null!;
        public CapabilityInvoker Invoker { get; private set; } = null!;
        public VoiceSessionCoordinator Coordinator { get; private set; } = null!;
        public FakeVoiceProvider Provider { get; } = new();
        public string OutputFolder { get; private set; } = "";
        public int StoredOutputs => _stored;
        public int CostRecords => _costs;

        public IReadOnlyList<string> Log
        {
            get { lock (_log) return [.. _log]; }
        }

        public static async Task<EphemeralKit> StartAsync()
        {
            var kit = new EphemeralKit { Harness = await GenerateHarness.StartAsync() };
            kit.OutputFolder = Path.Combine(kit.Harness.Folder, "ephemeral-outputs");
            Directory.CreateDirectory(kit.OutputFolder);
            kit.Invoker = new CapabilityInvoker(kit.Harness.Jobs,
                (message, _) => { lock (kit._log) kit._log.Add(message); },
                kit.OutputFolder,
                (_, _, _) => { Interlocked.Increment(ref kit._stored); throw new InvalidOperationException("an ephemeral call must not store output"); },
                _ => Interlocked.Increment(ref kit._costs),
                kit.Harness.Registry);
            kit.Coordinator = new VoiceSessionCoordinator(new HttpClient(new NoCallbacks()), (_, _) => { }, "http://127.0.0.1:18804");
            kit.Invoker.AttachVoiceAuthority(kit.Coordinator);
            return kit;
        }

        public async Task<OpenSession> OpenAsync()
        {
            var provenance = new JobProvenance(
                JobProvenance.CurrentSchemaVersion,
                new JobOrigin("redleaf", new JobAppReference("app", "nova", null, "Nova"), new JobEntrypoint("http", "/voice", "POST")),
                new JobActor("agent", "Nova", EntityId: "agent-1"),
                new JobBeneficiary("user", "user-1", "Test user"),
                [new JobContextReference("discussion", "discussion-1")],
                new JobTrace(), JobProvenanceAssurance.Verified, DateTimeOffset.UtcNow);
            var created = await Coordinator.CreateAsync(Provider, new VoiceSessionStart(
                "offer", "model", "voice", "instructions", "discussion-1", "ai-session-1", provenance), CancellationToken.None);
            return new OpenSession(created.Session.Id, provenance, Provider.LastRequest!.CallAuthorization!);
        }

        public Task CloseAsync(OpenSession session)
            => Coordinator.CloseAsync(session.Id, "user-1", trustedInfrastructure: false, CancellationToken.None);

        public Task<EphemeralResult> TtsAsync(VoiceCallAuthorization? token, string text, string provider = "fake-proxy",
            string? voice = null, CancellationToken ct = default)
            => Invoker.InvokeEphemeralAsync(Tts(token, text, provider, voice, stream: false), ct);

        public Task<EphemeralStream> TtsStreamAsync(VoiceCallAuthorization? token, string text, CancellationToken ct = default)
            => Invoker.InvokeEphemeralStreamAsync(Tts(token, text, "fake-proxy", null, stream: true), ct);

        public Task<EphemeralResult> SttAsync(VoiceCallAuthorization? token, byte[] audio)
            => Invoker.InvokeEphemeralAsync(new EphemeralInvocation
            {
                CapabilitySlug = "stt", ProviderName = "fake-stt", Authorization = token!,
                Parameters = new Dictionary<string, object?> { ["audio_base64"] = Convert.ToBase64String(audio), ["language"] = "fr" },
            }, CancellationToken.None);

        private static EphemeralInvocation Tts(VoiceCallAuthorization? token, string text, string provider, string? voice, bool stream)
        {
            var parameters = new Dictionary<string, object?> { ["text"] = text };
            if (voice is not null) parameters["voice"] = voice;
            if (stream) parameters["stream"] = true;
            return new EphemeralInvocation
            {
                CapabilitySlug = "tts", ProviderName = provider, Authorization = token!, Parameters = parameters,
            };
        }

        /// <summary>The aggregate result of a capability's trace, once its session is over.</summary>
        public async Task<JsonElement> TraceAsync(string slug)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var job = Harness.AllJobs().FirstOrDefault(j => j.CapabilitySlug == slug && j.Status == JobStatus.Completed);
                if (job?.ResultJson is { } json) return JsonDocument.Parse(json).RootElement;
                await Task.Delay(10);
            }
            throw new TimeoutException($"No finished {slug} trace");
        }

        /// <summary>Every canary found in any file under the harness folder (database, journal, outputs).</summary>
        public List<(string File, string Canary)> Scan(IEnumerable<(string Canary, string Text)> canaries)
        {
            SqliteConnection.ClearAllPools();
            var needles = canaries.SelectMany(c => new[] { (c.Canary, Bytes: Encoding.UTF8.GetBytes(c.Text)) }).ToList();
            var hits = new List<(string, string)>();
            foreach (var file in Directory.EnumerateFiles(Harness.Folder, "*", SearchOption.AllDirectories))
            {
                byte[] bytes;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    bytes = memory.ToArray();
                }
                foreach (var (name, needle) in needles)
                    if (bytes.AsSpan().IndexOf(needle) >= 0) hits.Add((file, name));
            }
            return hits;
        }

        public async ValueTask DisposeAsync() => await Harness.DisposeAsync();
    }

    private sealed class NoCallbacks : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class FakeVoiceProvider : IVoiceSessionProvider
    {
        public Func<VoiceSessionCreateRequest, Task>? OnCreate { get; set; }
        public VoiceSessionCreateRequest? LastRequest { get; private set; }
        public string VoiceProviderId => "fake-pipeline";
        public string DefaultModel => "model";
        public string DefaultVoice => "voice";

        public async Task<VoiceSessionCreateResult> CreateVoiceSessionAsync(VoiceSessionCreateRequest request,
            Func<VoiceProviderEvent, Task> onEvent, CancellationToken ct)
        {
            LastRequest = request;
            if (OnCreate is not null) await OnCreate(request);
            return new VoiceSessionCreateResult("provider-session", "answer");
        }

        public Task SendDelegationUpdateAsync(string providerSessionId, string delegationId, VoiceDelegationUpdate update,
            CancellationToken ct) => Task.CompletedTask;

        public Task CloseVoiceSessionAsync(string providerSessionId, CancellationToken ct) => Task.CompletedTask;
    }
}
