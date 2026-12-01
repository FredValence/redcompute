using System.Text.Json.Nodes;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk.Hosting;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// A node that floods <c>runtime.changed</c> (review P4-P7, item 8). NodeHub gathers the pushes per node for a short
/// window, the latest state of each runtime winning, so the registry, its observers and the cache file see a handful of
/// updates rather than one per push. The cache write is deferred out of the registry's lock and versioned: a write
/// snapshotted before a revoke never overwrites the revoke, and nothing brings back a forgotten node's file.
/// </summary>
public sealed class RuntimeChangeFloodTests : IAsyncLifetime
{
    private const int Pushes = 5000;
    private readonly string _node = RemoteId(1);
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "rc-flood-cache-" + Guid.NewGuid().ToString("N"));
    private NodeRegistry _registry = null!;
    private NodeHub _hub = null!;
    private PipedNode? _piped;

    public Task InitializeAsync()
    {
        _registry = Registry(_cache);
        _registry.ApplyKernelNodes([Kernel(_node)]);
        _hub = new NodeHub(_registry, _ => { });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_piped is not null) await _piped.DisposeAsync();
        await _hub.DisposeAsync();
        await _registry.FlushCacheAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (Directory.Exists(_cache)) Directory.Delete(_cache, recursive: true);
    }

    private string CacheFile => Path.Combine(_cache, _node + ".json");

    [Fact]
    public async Task A_batch_taken_before_a_runtime_list_is_applied_before_it_and_never_overwrites_it()
    {
        // Review follow-up 1: the window's batch is taken, then the link-up runtime.list answer (newer) lands before the
        // batch is applied. The batch must go first and the list win.
        _piped = new PipedNode(_hub, _node, nodeHandler: new RuntimeNodeHandler(), features: RuntimeNodeHandler.Phase4Features);
        await WaitAsync(() => _registry.RuntimesOf(_node).Count == 1, "the runtime list");
        var session = _piped.Client.Session!;

        for (var round = 0; round < 5; round++)
        {
            var listPort = 8300 + round;
            var list = RemoteRuntimeReport.ParseList(System.Text.Json.JsonSerializer.SerializeToElement(
                new JsonArray(RuntimeNodeHandler.ComfyUi(status: "running", port: listPort))));
            Task? listed = null;
            var gap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _hub.RuntimeBatchTaken = id =>
            {
                if (id != _node) return;
                _hub.RuntimeBatchTaken = null;
                // The list answer arrives in the gap. Given time to land: without one apply lock it would land now.
                listed = Task.Run(() => _hub.ApplyRuntimes(_node, list, whole: true));
                listed.Wait(TimeSpan.FromMilliseconds(300));
                gap.TrySetResult();
            };

            await session.NotifyAsync("runtime.changed", RuntimeNodeHandler.ComfyUi(status: "stopped", port: 8200));
            await gap.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await listed!.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(_hub.RuntimeChangeWindow * 2); // nothing else is pending

            Assert.Equal((BackendStatus.Running, listPort), (_registry.RuntimesOf(_node).Single().Status, _registry.RuntimesOf(_node).Single().Ports.Single()));
            await _registry.FlushCacheAsync();
            var cached = JsonNode.Parse(File.ReadAllText(CacheFile))!["runtimes"]!.AsArray().Single()!;
            Assert.Equal(("running", listPort), ((string?)cached["status"], (int)cached["ports"]![0]!));
        }
    }

    [Fact]
    public async Task A_flood_of_runtime_changes_costs_a_few_updates_and_the_latest_state_wins()
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = watchdog.Token;
        var closeWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hub.WaitForRuntimeChangeWindow = token => closeWindow.Task.WaitAsync(token);

        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtimes = _hub.RemoteHost(_node).Runtimes;
        void RuntimeListed(HostRuntime _) => initial.TrySetResult();
        runtimes.Changed += RuntimeListed;
        _piped = new PipedNode(_hub, _node, nodeHandler: new RuntimeNodeHandler(), features: RuntimeNodeHandler.Phase4Features);
        await initial.Task.WaitAsync(ct);
        runtimes.Changed -= RuntimeListed;
        await _registry.FlushCacheAsync().WaitAsync(ct);

        var updates = 0;
        var changed = new TaskCompletionSource<HostRuntime>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = 0;
        _registry.Updated += id => { if (id == _node) Interlocked.Increment(ref updates); };
        runtimes.Changed += runtime =>
        {
            Interlocked.Increment(ref observed);
            changed.TrySetResult(runtime);
        };
        var writesBefore = _registry.CacheWrites;

        var session = _piped.Client.Session!;
        for (var i = 0; i < Pushes - 1; i++)
            await session.NotifyAsync("runtime.changed", RuntimeNodeHandler.ComfyUi(status: i % 2 == 0 ? "starting" : "stopped", port: 9000 + i % 7), ct);
        await session.NotifyAsync("runtime.changed", RuntimeNodeHandler.ComfyUi(status: "running", port: 8199), ct);

        // A control reply proves that every preceding notification was handled on the ordered control channel.
        await Assert.ThrowsAsync<RedCompute.NodeLink.LinkRpcException>(
            () => session.CallAsync("test.runtime-flood-barrier", ct: ct));
        Assert.Equal(0, Volatile.Read(ref updates));
        closeWindow.SetResult();

        var latest = await changed.Task.WaitAsync(ct);
        await _registry.FlushCacheAsync().WaitAsync(ct);
        Assert.Equal((BackendStatus.Running, 8199), (latest.Status, latest.Ports.Single()));
        Assert.Equal(1, Volatile.Read(ref updates));
        Assert.Equal(1, Volatile.Read(ref observed));
        Assert.Equal(1, _registry.CacheWrites - writesBefore);

        // The cache holds the last state.
        var cached = JsonNode.Parse(File.ReadAllText(CacheFile))!["runtimes"]!.AsArray().Single()!;
        Assert.Equal(("running", 8199), ((string?)cached["status"], (int)cached["ports"]![0]!));
    }

    [Fact]
    public async Task A_deferred_cache_write_never_overwrites_a_later_revoke()
    {
        for (var round = 0; round < 50; round++)
        {
            var node = RemoteId(100 + round);
            _registry.ApplyKernelNodes([Kernel(_node), Kernel(node)]);
            // The change's cache write is snapshotted now and written by the drainer, most likely after the revoke below.
            Assert.True(_registry.ApplyRuntimeChanges(node, [RemoteRuntimeReport.Parse(System.Text.Json.JsonSerializer.SerializeToElement(
                RuntimeNodeHandler.ComfyUi(status: "running")))!]));
            _registry.MarkRevoked(node, "revoked_by_owner");
            await _registry.FlushCacheAsync();
            var file = JsonNode.Parse(File.ReadAllText(Path.Combine(_cache, node + ".json")))!;
            Assert.True((bool)file["revoked"]!, $"round {round}: the revoke was overwritten by an older snapshot");
        }
    }

    [Fact]
    public async Task A_forgotten_nodes_cache_is_never_written_back()
    {
        for (var round = 0; round < 50; round++)
        {
            var node = RemoteId(200 + round);
            _registry.ApplyKernelNodes([Kernel(_node), Kernel(node)]);
            Assert.True(_registry.ApplyRuntimeChanges(node, [RemoteRuntimeReport.Parse(System.Text.Json.JsonSerializer.SerializeToElement(
                RuntimeNodeHandler.ComfyUi(status: "running")))!]));
            _registry.ApplyKernelNodes([Kernel(_node)]); // forgotten: its file is deleted
            await _registry.FlushCacheAsync();
            Assert.False(File.Exists(Path.Combine(_cache, node + ".json")), $"round {round}: a deferred write brought the file back");
        }
    }
}
