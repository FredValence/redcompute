using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// Session reads are served from RedLeaf's entity, which the provider's save reaches through a debounced
// queue. POST /ai-session/sessions/{id}/resume must not answer success while a read that starts
// afterwards still says Stopped: it waits (bounded) for that session's own mirror write.
[Collection("Unified session endpoint mapping")]
public sealed class ResumeReadYourWritesTests
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(600);

    [Fact]
    public async Task Read_right_after_a_resume_does_not_report_stopped_while_the_queued_mirror_is_slow()
    {
        var mirror = new Mirror();
        // The awaited write is slower than the resume itself, far faster than the queue's debounce.
        var settle = (UnifiedSessionInfo _, CancellationToken ct) => mirror.WriteAsync("Idle", TimeSpan.FromMilliseconds(150), ct);

        var (resumeStatus, session) = await ResumeThenReadAsync(mirror, settle);

        Assert.Equal(200, resumeStatus);
        Assert.NotEqual("Stopped", session);
        Assert.Equal("Idle", session);
    }

    [Fact]
    public async Task Resume_still_answers_when_the_write_never_settles_and_the_read_then_shows_the_stored_state()
    {
        var mirror = new Mirror();
        var settle = (UnifiedSessionInfo _, CancellationToken ct) => SessionMirrorSettle.BoundedAsync(
            token => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMilliseconds(100), (_) => { }, ct);

        var clock = Stopwatch.StartNew();
        var (resumeStatus, session) = await ResumeThenReadAsync(mirror, settle);

        // Answered after the bound, not after the hang; the read is what RedLeaf holds until the queued upsert lands.
        Assert.Equal(200, resumeStatus);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"resume took {clock.Elapsed}");
        Assert.Equal("Stopped", session);
        await mirror.LandedAsync;
        Assert.Equal("Idle", mirror.Status);
    }

    [Fact]
    public async Task Bounded_wait_reports_completion_timeout_failure_and_a_caller_that_left_without_throwing()
    {
        var logs = new List<string>();
        Assert.True(await SessionMirrorSettle.BoundedAsync(_ => Task.CompletedTask, TimeSpan.FromSeconds(1), logs.Add, default));
        Assert.Empty(logs);

        var clock = Stopwatch.StartNew();
        Assert.False(await SessionMirrorSettle.BoundedAsync(ct => Task.Delay(Timeout.Infinite, ct), TimeSpan.FromMilliseconds(50), logs.Add, default));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));

        Assert.False(await SessionMirrorSettle.BoundedAsync(_ => throw new HttpRequestException("RedLeaf down"), TimeSpan.FromSeconds(1), logs.Add, default));

        using var left = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        Assert.False(await SessionMirrorSettle.BoundedAsync(ct => Task.Delay(Timeout.Infinite, ct), TimeSpan.FromSeconds(30), logs.Add, left.Token));
        Assert.Equal(3, logs.Count);
        Assert.Contains("RedLeaf down", logs[1]);
    }

    private static async Task<(int ResumeStatus, string ReadStatus)> ResumeThenReadAsync(
        Mirror mirror, Func<UnifiedSessionInfo, CancellationToken, Task> settle)
    {
        var provider = DispatchProxy.Create<SessionWorkStateTests.ITestProvider, ResumableProvider>();
        ((ResumableProvider)(object)provider).Mirror = mirror;
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var registry = new CapabilityRegistry();
        registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "AI Session" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["test"] = provider }, "test");
        await using var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), registry, new NullJobs(), (_, _) => { }, f.Config,
            redLeafReader: Reader(mirror), attachmentStore: f.Attachments, inputQueue: f.Service(),
            settleMirror: settle);

        var resumed = await InvokeAsync(app, "POST", "/ai-session/sessions/{id}/resume");
        // The caller acts at once on the answer: its read starts after the resume's response.
        var read = await InvokeAsync(app, "GET", "/ai-session/sessions/{id}", "?tail=0");
        var status = JsonDocument.Parse(read.Body).RootElement.GetProperty("session").GetProperty("status");
        return (resumed.Status, status.ValueKind == JsonValueKind.Number
            ? ((SessionStatus)status.GetInt32()).ToString() : status.GetString()!);
    }

    private static async Task<(int Status, string Body)> InvokeAsync(WebApplication app, string method, string pattern, string? query = null)
    {
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Single(item => item.RoutePattern.RawText == pattern
                && item.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "signed")),
        };
        context.SetEndpoint(endpoint);
        context.Request.Method = method;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        context.Request.RouteValues["id"] = "session-1";
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    private static RedLeafSessionReader Reader(Mirror mirror)
    {
        var config = new RedComputeConfig { RedLeafUrl = "http://redleaf" };
        var log = new Action<string, Guid?>((_, _) => { });
        var quality = new QualityModeService(config, log, new ProviderConfigService(config, log),
            new HttpClient(new Entity(mirror)),
            Path.Combine(Path.GetTempPath(), $"redcompute-resume-ryw-{Guid.NewGuid():N}.json"),
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));
        return new RedLeafSessionReader(new HttpClient(new Entity(mirror)) { BaseAddress = new Uri("http://redleaf/") }, quality);
    }

    /// <summary>RedLeaf's `ai-session` entity as the read sees it.</summary>
    public sealed class Mirror
    {
        private readonly TaskCompletionSource _landed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _status = "Stopped";
        public string Status { get { lock (this) return _status; } }
        public Task LandedAsync => _landed.Task;

        public async Task WriteAsync(string status, TimeSpan latency, CancellationToken ct)
        {
            await Task.Delay(latency, ct);
            lock (this) _status = status;
            _landed.TrySetResult();
        }
    }

    private sealed class Entity(Mirror mirror) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = new
            {
                items = new[]
                {
                    new
                    {
                        id = "entity-1", name = "Worker",
                        data = JsonSerializer.Serialize(new
                        {
                            session_id = "session-1", provider = "test", status = mirror.Status, user_id = "owner",
                            started_at = "2026-10-24T10:00:00Z", message_count = 1,
                        }),
                    },
                },
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>A stopped session whose resume sets the live status at once and, like the provider's
    /// save, only queues the mirror write behind the debounce.</summary>
    public class ResumableProvider : DispatchProxy
    {
        public Mirror Mirror { get; set; } = null!;
        private SessionStatus _live = SessionStatus.Stopped;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => SessionProviderProxy.Route(method, args, InvokeProvider);

        private UnifiedSessionInfo Info() => new()
        {
            Id = "session-1", Provider = "test", ProjectName = "p", ProjectPath = "/p", Status = _live, StartedAt = DateTimeOffset.UtcNow, UserId = "owner",
        };

        private object? InvokeProvider(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ProviderId": return "test";
                case "get_ProviderDisplayName": return "Test";
                case "get_Capabilities": return SessionCapabilities.PersistentSessions | SessionCapabilities.Resume;
                case "get_Name": return "Test";
                case "get_SupportedAccessLevels": return (IReadOnlyList<string>)[];
                case "get_LastStartErrorCode": return null;
                case "get_CapabilitySlug": return "ai-session";
                case "get_HealthCheckInterval": return TimeSpan.FromSeconds(10);
                case nameof(ISessionProvider.GetSession): return (Info(), new List<UnifiedMessageRecord>());
                case nameof(ISessionProvider.GetPendingQuestions): return (IReadOnlyList<PendingSessionQuestion>)[];
                case nameof(ISessionProvider.GetBackgroundTasks): return (IReadOnlyList<BackgroundTaskInfo>)[];
                case nameof(ISessionProvider.ResumeSessionAsync):
                    _live = SessionStatus.Idle;
                    var mirror = Mirror;
                    // The debounced queue: lands later, whatever the resume does.
                    _ = Task.Run(() => mirror.WriteAsync("Idle", Debounce, CancellationToken.None));
                    return Task.FromResult<UnifiedSessionInfo?>(Info());
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class NullJobs : IJobTracker
    {
        public JobRecord CreateJob(JobSubmission submission) => new()
            { CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName };
        public void MarkRunning(Guid jobId) { }
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) { }
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null) { }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }
}
