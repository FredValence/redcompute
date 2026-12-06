using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Data;
using RedCompute.App.Services;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;

namespace RedCompute.App.Tests;

/// <summary>One request a <see cref="FakeBackend"/> received.</summary>
public sealed record BackendRequest(string Method, string Path, IReadOnlyDictionary<string, string?[]> Headers, byte[] Body)
{
    public string BodyText => Encoding.UTF8.GetString(Body);
}

/// <summary>A local HTTP server standing in for a proxy provider's Python backend.</summary>
public sealed class FakeBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<BackendRequest> _requests = [];

    /// <summary>Answers every request. The default is 200 <c>audio/wav</c> with <see cref="DefaultBody"/>.</summary>
    public Func<HttpContext, Task>? Handler { get; set; }

    public static byte[] DefaultBody { get; } = Encoding.ASCII.GetBytes("RIFF-fake-wav-bytes");

    public string Url { get; }

    public IReadOnlyList<BackendRequest> Requests
    {
        get { lock (_requests) return [.. _requests]; }
    }

    private FakeBackend(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public static async Task<FakeBackend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeBackend? self = null;
        app.Run(async ctx =>
        {
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            var headers = ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray()!, StringComparer.OrdinalIgnoreCase);
            lock (self!._requests)
                self._requests.Add(new BackendRequest(ctx.Request.Method, ctx.Request.Path.Value ?? "", headers, buffer.ToArray()));
            ctx.Items["BodyText"] = Encoding.UTF8.GetString(buffer.ToArray());
            if (self.Handler is { } handler)
            {
                await handler(ctx);
                return;
            }
            ctx.Response.ContentType = "audio/wav";
            await ctx.Response.Body.WriteAsync(DefaultBody);
        });
        await app.StartAsync();
        self = new FakeBackend(app, app.Urls.Single());
        return self;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>A proxy provider shaped like TtsLocal: <c>IsProxy</c>, a generate path, a voice-to-speaker transform.</summary>
public sealed class FakeProxyProvider(string slug, string baseUrl, string name = "fake-proxy", string generatePath = "/synthesize/wav") : IPluginProvider
{
    public Func<Dictionary<string, object?>, string?>? Prepare { get; set; }
    public bool ThrowOnPrepare { get; set; }

    /// <summary>When set, preparation waits for it and ignores cancellation, like a slow voice load would.</summary>
    public TaskCompletionSource? PrepareGate { get; set; }
    public TaskCompletionSource PrepareEntered { get; } = new();
    public int ExecuteCalls { get; private set; }

    /// <summary>Runs when the provider is asked for its status, which is when admission asks it.</summary>
    public Action? OnGetStatus { get; set; }

    /// <summary>What the provider reports. While it is not Running it has no address to reach, like a stopped backend.</summary>
    public BackendStatus Status { get; set; } = BackendStatus.Running;

    public string Name => name;
    public string CapabilitySlug => slug;
    public string DisplayName => "Fake proxy";
    public string ProviderType => "FakeProxy";
    public bool IsProxy => true;
    public string ProxyGeneratePath => generatePath;
    public bool SupportsProgress => false;
    public bool SupportsRerun => false;
    public TimeSpan HealthCheckInterval => TimeSpan.FromSeconds(30);
    public ReturnSchema OutputSchema => new() { ContentType = "audio/wav" };

    public Dictionary<string, ParameterSchema> InputParameters => slug == "stt"
        ? new()
        {
            ["audio"] = new ParameterSchema { Type = "file", Required = true },
            ["language"] = new ParameterSchema { Type = "string", Required = false },
        }
        : new()
        {
            ["text"] = new ParameterSchema { Type = "string", Required = true },
            ["voice"] = new ParameterSchema { Type = "string", Required = false },
            ["stream"] = new ParameterSchema { Type = "boolean", Required = false },
        };

    public Dictionary<string, string> ValidateParameters(Dictionary<string, object?> parameters)
        => parameters.GetValueOrDefault("text")?.ToString() == "forbidden"
            ? new() { ["text"] = "custom rejection" }
            : new();

    public Dictionary<string, object?> TransformParameters(Dictionary<string, object?> parameters)
    {
        if (parameters.Remove("voice", out var voice)) parameters["speaker"] = voice;
        return parameters;
    }

    public async Task<string?> PrepareAsync(Dictionary<string, object?> body, string proxyUrl, CancellationToken ct = default)
    {
        PrepareEntered.TrySetResult();
        if (PrepareGate is { } gate) await gate.Task;
        if (ThrowOnPrepare) throw new InvalidOperationException("prepare exploded");
        return Prepare?.Invoke(body);
    }

    public Task<bool> StartAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default)
    {
        OnGetStatus?.Invoke();
        return Task.FromResult(Status);
    }
    public string? GetProxyTargetUrl() => Status == BackendStatus.Running ? baseUrl : null;
    public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default)
    {
        ExecuteCalls++;
        return Task.FromResult<JobResult?>(null);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A non-proxy provider whose <see cref="Script"/> decides what each execution does.</summary>
public sealed class ScriptedProvider(string slug, string name = "scripted") : IPluginProvider
{
    private readonly List<JobRequest> _requests = [];

    public Func<JobRequest, CancellationToken, Task<JobResult?>> Script { get; set; }
        = (_, _) => Task.FromResult<JobResult?>(new JobResult { Success = true, ResultJson = """{"ok":true}""" });

    public IReadOnlyList<JobRequest> Requests
    {
        get { lock (_requests) return [.. _requests]; }
    }

    public string Name => name;
    public string CapabilitySlug => slug;
    public string DisplayName => "Scripted";
    public string ProviderType => "Scripted";
    public bool IsProxy => false;
    public bool SupportsProgress => false;
    public bool SupportsRerun => false;
    public TimeSpan HealthCheckInterval => TimeSpan.FromSeconds(30);
    public ReturnSchema OutputSchema => new() { ContentType = "application/json" };
    public Dictionary<string, ParameterSchema> InputParameters => new()
    {
        ["prompt"] = new ParameterSchema { Type = "string", Required = true },
    };
    public Task<bool> StartAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(BackendStatus.Running);
    public string? GetProxyTargetUrl() => null;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default)
    {
        lock (_requests) _requests.Add(request);
        return Script(request, ct);
    }
}

/// <summary>
/// A real <see cref="WebApplication"/> mapping <see cref="GenericCapabilityEndpoints"/> over a real job database,
/// with a recording log. <c>image-gen</c> is a <see cref="ScriptedProvider"/>, <c>tts</c> a
/// <see cref="FakeProxyProvider"/> over a <see cref="FakeBackend"/>.
/// </summary>
public sealed class GenerateHarness : IAsyncDisposable
{
    public const string NodeZero = "node_01JCZ0000000000000000CHAR";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "redcompute-generate-char-tests", Guid.NewGuid().ToString("N"));
    private readonly List<(string Message, Guid? JobId)> _log = [];

    public JobTrackingService Jobs { get; private set; } = null!;
    public CapabilityRegistry Registry { get; private set; } = null!;
    public ScriptedProvider Scripted { get; } = new("image-gen");
    public FakeBackend Backend { get; private set; } = null!;
    public FakeProxyProvider Proxy { get; private set; } = null!;
    public FakeProxyProvider Stt { get; private set; } = null!;
    public WebApplication App { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public string DatabasePath => Path.Combine(_directory, "jobs.db");
    public string Folder => _directory;
    /// <summary>Where the route writes job outputs in a test: inside the harness folder, never the data root.</summary>
    public string OutputFolder => Path.Combine(_directory, "outputs");

    public IReadOnlyList<(string Message, Guid? JobId)> Log
    {
        get { lock (_log) return [.. _log]; }
    }

    public static async Task<GenerateHarness> StartAsync(Action<WebApplication, EndpointRegistry, CapabilityRegistry, JobTrackingService>? extra = null)
    {
        var harness = new GenerateHarness();
        await harness.InitializeAsync(extra);
        return harness;
    }

    private async Task InitializeAsync(Action<WebApplication, EndpointRegistry, CapabilityRegistry, JobTrackingService>? extra)
    {
        Directory.CreateDirectory(_directory);
        using (var db = new RedComputeDbContext(DatabasePath))
        {
            db.Database.EnsureCreated();
            db.MigrateSchema();
        }
        Jobs = new JobTrackingService(() => new RedComputeDbContext(DatabasePath));
        Backend = await FakeBackend.StartAsync();
        Proxy = new FakeProxyProvider("tts", Backend.Url);
        Stt = new FakeProxyProvider("stt", Backend.Url, "fake-stt", "/transcribe");

        Registry = new CapabilityRegistry();
        Registry.Register("image-gen", new CapabilityDefinition { Slug = "image-gen", DisplayName = "Image", Description = "Image test" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { [Scripted.Name] = Scripted }, Scripted.Name);
        Registry.Register("tts", new CapabilityDefinition { Slug = "tts", DisplayName = "TTS", Description = "TTS test" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { [Proxy.Name] = Proxy }, Proxy.Name);

        Registry.Register("stt", new CapabilityDefinition { Slug = "stt", DisplayName = "STT", Description = "STT test" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { [Stt.Name] = Stt }, Stt.Name);

        var nodes = new NodeRegistry(
            new NodeIdentityResult(new NodeIdentity(NodeZero, DateTimeOffset.UtcNow.AddDays(-1), NodeZero), true, false, null),
            NodeRegistryTests.Platform(), "0.2.0", DateTimeOffset.UtcNow, () => DateTimeOffset.UtcNow);
        Jobs.StampNodeId = nodes.StampNodeId;

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        App = builder.Build();
        var endpoints = new EndpointRegistry(App);
        GenericCapabilityEndpoints.Map(App, endpoints, Registry, Jobs, (message, jobId) =>
        {
            lock (_log) _log.Add((message, jobId));
        }, nodes: nodes, outputDirectory: OutputFolder);
        extra?.Invoke(App, endpoints, Registry, Jobs);
        await App.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(App.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
        Client.DefaultRequestHeaders.Add("X-System-Reason", "generate characterization test");
    }

    public Task<HttpResponseMessage> PostAsync(string path, string json, Action<HttpRequestMessage>? configure = null,
        CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        configure?.Invoke(request);
        return Client.SendAsync(request, ct);
    }

    /// <summary>The newest job of a capability, waiting for one to exist.</summary>
    public async Task<JobRecord> WaitForJobAsync(string slug, Func<JobRecord, bool>? until = null, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var job = Jobs.GetJobsSince(DateTimeOffset.UtcNow.AddHours(-1))
                .Where(j => j.CapabilitySlug == slug).OrderByDescending(j => j.QueuedAt).FirstOrDefault();
            if (job is not null && (until?.Invoke(job) ?? true)) return job;
            await Task.Delay(10);
        }
        throw new TimeoutException($"No {slug} job reached the awaited state within {seconds} s");
    }

    public IReadOnlyList<JobRecord> AllJobs() => Jobs.GetJobsSince(DateTimeOffset.UtcNow.AddHours(-1));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        // An async job runs on after its answer and can still hold jobs.db.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && AllJobs().Any(j => Jobs.HasActiveExecutionForTests(j.Id)))
            await Task.Delay(10);
        await App.DisposeAsync();
        await Backend.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class JobTrackingServiceTestExtensions
{
    /// <summary><c>HasActiveExecution</c> is internal to the App; the test assembly sees it through InternalsVisibleTo.</summary>
    internal static bool HasActiveExecutionForTests(this JobTrackingService jobs, Guid id) => jobs.HasActiveExecution(id);
}
