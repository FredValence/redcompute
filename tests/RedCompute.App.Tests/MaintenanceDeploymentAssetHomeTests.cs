using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// The asset-home guard inside <see cref="MaintenanceDeploymentCoordinator"/>, end to end through <c>ArmAsync</c> and the drain:
/// temporary checkouts, a real request file, the real stage reader and fence reader over temporary folders, a fake RedLeaf rows
/// answer and a fake handoff that only writes a sentinel file. No real <c>handoff-staged.ps1</c> or <c>deploy-staged.ps1</c> ever
/// runs (the checkout's handoff script throws if it did), so "no process stops" is the sentinel's absence.
/// </summary>
public sealed class MaintenanceDeploymentAssetHomeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-deploy-asset-home-" + Guid.NewGuid().ToString("N"));
    private readonly string _leafRoot;
    private readonly string _receipts;
    private readonly string _stage;
    private readonly string _update;
    private readonly string _sentinel;
    private readonly string _checkpoint;
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentQueue<string> _states = new();
    private volatile NodeHomesAnswer _rows = NodeHomesAnswer.Of(0, []);
    private int _rowsAsked;
    private int _drains;
    private Action? _duringDrain;

    public MaintenanceDeploymentAssetHomeTests()
    {
        _leafRoot = Path.Combine(_root, "redleaf");
        _receipts = Path.Combine(_leafRoot, "src", "RedLeaf.App", "bin", "Release", ".rebuild-receipts");
        _stage = Path.Combine(_leafRoot, "src", "RedLeaf.App", "bin", "Release", ".rebuild-staging", "run", "net9.0-windows");
        _update = Path.Combine(_root, "localappdata", "RedLeaf", "update");
        _sentinel = Path.Combine(_root, "handoff-launched.txt");
        _checkpoint = Path.Combine(_root, "planned-restart.json");
        Directory.CreateDirectory(Path.Combine(_root, "redcompute"));
        Directory.CreateDirectory(_receipts);
        Directory.CreateDirectory(_stage);
        File.WriteAllText(Path.Combine(_leafRoot, "handoff-staged.ps1"), "throw 'A test must never run the real handoff'");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task An_incompatible_stage_is_refused_at_admission_while_RedLeaf_keeps_an_asset_on_a_node()
    {
        _rows = NodeHomesAnswer.Of(2, ["lab-asset-1.png", "lab-asset-2.png"]);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r1"), CancellationToken.None);

        Assert.False(admission.Accepted);
        Assert.Equal(AssetHomeDeployRefusal.IncompatibleBuild, admission.Error);
        Assert.Contains("lab-asset-1.png", admission.Message);
        Assert.Contains("hand every asset back", admission.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("leaf-compat.json", admission.Message);
        AssertNothingStarted(coordinator);
    }

    [Fact]
    public async Task A_node_home_that_appears_during_the_drain_is_refused_before_the_handoff()
    {
        _duringDrain = () => _rows = NodeHomesAnswer.Of(1, ["moved-during-drain.png"]);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r2"), CancellationToken.None);
        Assert.True(admission.Accepted);
        await UntilSettledAsync(coordinator);

        Assert.False(File.Exists(_sentinel), "the handoff was launched");
        Assert.DoesNotContain("launching", _states);
        Assert.False(coordinator.IsDraining, "queue delivery stays paused");
        Assert.False(File.Exists(_checkpoint));
        Assert.Equal(2, _rowsAsked);
        using var receipt = JsonDocument.Parse(File.ReadAllText(ReceiptPath("r2")));
        Assert.Equal("failed", receipt.RootElement.GetProperty("state").GetString());
        Assert.Equal(AssetHomeDeployRefusal.IncompatibleBuild, receipt.RootElement.GetProperty("code").GetString());
        Assert.Contains("moved-during-drain.png", receipt.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_compatible_stage_launches_without_asking_RedLeaf()
    {
        File.WriteAllText(Path.Combine(_stage, AssetHomeDeployGuard.MarkerFileName), AssetHomeDeployGuardTests.CompatibleMarker);
        _rows = NodeHomesAnswer.Of(1, ["kept-on-node.png"]);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r3"), CancellationToken.None);

        Assert.True(admission.Accepted);
        await AssertLaunchedAsync(coordinator);
        Assert.Equal(0, _rowsAsked);
    }

    [Fact]
    public async Task An_incompatible_stage_launches_once_every_asset_was_handed_back()
    {
        _rows = NodeHomesAnswer.Of(0, []);
        File.WriteAllText(Path.Combine(_stage, AssetHomeDeployGuard.MarkerFileName), "{not json");
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r4"), CancellationToken.None);

        Assert.True(admission.Accepted);
        await AssertLaunchedAsync(coordinator);
        Assert.Equal(2, _rowsAsked);
    }

    [Theory]
    [InlineData("asset-home-fence.json", """{"schemaVersion":1,"kernel":"","launcher":"","assetIds":["a.png"]}""")]
    [InlineData("asset-home-fence.json.bak", "unreadable")]
    public async Task An_unreachable_RedLeaf_with_its_fence_present_is_refused(string fenceFile, string content)
    {
        _rows = NodeHomesAnswer.Failed("unreachable: ConnectionError");
        Directory.CreateDirectory(_update);
        File.WriteAllText(Path.Combine(_update, fenceFile), content);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r5"), CancellationToken.None);

        Assert.False(admission.Accepted);
        Assert.Equal(AssetHomeDeployRefusal.CheckUnavailable, admission.Error);
        AssertNothingStarted(coordinator);
    }

    [Fact]
    public async Task An_unreachable_RedLeaf_without_a_fence_launches_and_says_so()
    {
        _rows = NodeHomesAnswer.Failed("HTTP 404");
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r6"), CancellationToken.None);

        Assert.True(admission.Accepted);
        await AssertLaunchedAsync(coordinator);
        Assert.Contains(_log, line => line.Contains("could not be asked (HTTP 404)", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(AssetHomeDeployGuardTests.IncompatibleMarkers), MemberType = typeof(AssetHomeDeployGuardTests))]
    public async Task A_malformed_or_other_schema_marker_counts_as_incompatible(string marker)
    {
        File.WriteAllText(Path.Combine(_stage, AssetHomeDeployGuard.MarkerFileName), marker);
        _rows = NodeHomesAnswer.Of(1, ["kept-on-node.png"]);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r7"), CancellationToken.None);

        Assert.False(admission.Accepted);
        Assert.Equal(AssetHomeDeployRefusal.IncompatibleBuild, admission.Error);
        Assert.Equal(0, _drains);
    }

    [Fact]
    public async Task A_RedLeaf_request_without_a_stage_is_not_checked()
    {
        _rows = NodeHomesAnswer.Of(1, ["kept-on-node.png"]);
        var coordinator = Coordinator();

        var admission = await coordinator.ArmAsync(Request("r8", stage: null), CancellationToken.None);

        Assert.True(admission.Accepted);
        await AssertLaunchedAsync(coordinator);
        Assert.Equal(0, _rowsAsked);
    }

    private MaintenanceDeploymentCoordinator Coordinator()
    {
        var guard = new AssetHomeDeployGuard(
            AssetHomeDeployGuard.StageIsCompatible,
            _ =>
            {
                Interlocked.Increment(ref _rowsAsked);
                return Task.FromResult(_rows);
            },
            () => AssetHomeDeployGuard.FencePresent(_update),
            _log.Enqueue);
        var coordinator = new MaintenanceDeploymentCoordinator(new CapabilityRegistry(), (message, _) => _log.Enqueue(message),
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(5), guard,
            new MaintenanceDeploymentSeams(Path.Combine(_root, "redcompute"), _leafRoot, FakeHandoff, _checkpoint));
        coordinator.AttachDeliveryQuiescence(_ =>
        {
            Interlocked.Increment(ref _drains);
            _duringDrain?.Invoke();
            return Task.CompletedTask;
        });
        coordinator.StatusChanged += status => _states.Enqueue(status.State);
        return coordinator;
    }

    /// <summary>Stands in for handoff-staged.ps1: records that it ran, then reports a failure so the coordinator settles.</summary>
    private Task FakeHandoff(string repositoryRoot, string handoffScript, string requestPath)
    {
        File.WriteAllText(_sentinel, requestPath);
        using var request = JsonDocument.Parse(File.ReadAllText(requestPath));
        File.WriteAllText(request.RootElement.GetProperty("receiptPath").GetString()!,
            """{"state":"failed","error":"fake handoff: nothing was stopped"}""");
        return Task.CompletedTask;
    }

    private string ReceiptPath(string runId) => Path.Combine(_receipts, $"redleaf-rebuild-{runId}.json");

    private string Request(string runId, string? stage = "")
    {
        var path = Path.Combine(_receipts, $"redleaf-rebuild-{runId}.request.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            runId,
            leafStageDirectory = stage is null ? null : _stage,
            computeRoot = (string?)null,
            receiptPath = ReceiptPath(runId),
        }));
        return path;
    }

    /// <summary>
    /// A refusal at admission returns before <c>ArmAsync</c> starts the background drain, so there is nothing to wait for: what
    /// has not started by now never starts.
    /// </summary>
    private void AssertNothingStarted(MaintenanceDeploymentCoordinator coordinator)
    {
        Assert.Equal(0, _drains);
        Assert.False(File.Exists(_sentinel), "the handoff was launched");
        Assert.Equal("idle", coordinator.Status.State);
        Assert.False(coordinator.IsDraining);
        Assert.Empty(_states);
        Assert.False(File.Exists(_checkpoint));
    }

    private async Task AssertLaunchedAsync(MaintenanceDeploymentCoordinator coordinator)
    {
        await UntilSettledAsync(coordinator);
        Assert.True(File.Exists(_sentinel), "the handoff was not launched");
        Assert.Contains("launching", _states);
        Assert.Contains(_log, line => line.Contains("handed to the Windows desktop", StringComparison.Ordinal));
    }

    /// <summary>
    /// Waits for the background <c>DrainAndLaunchAsync</c> to finish. Every accepted run here ends in its catch (a refusal, or the
    /// fake handoff's failed receipt), which sets the status to "failed", then writes the failure receipt, then logs "cancelled
    /// without stopping RedCompute" as its very last step. The status alone comes before the receipt, so the log line is the
    /// terminal signal.
    /// </summary>
    private async Task UntilSettledAsync(MaintenanceDeploymentCoordinator coordinator)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!(coordinator.Status.State == "failed"
            && _log.Any(line => line.Contains("cancelled without stopping RedCompute", StringComparison.Ordinal))))
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"the deployment did not settle within 30 s (status {coordinator.Status.State})");
            await Task.Delay(20);
        }
    }
}
