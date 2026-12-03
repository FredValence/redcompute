using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.App.Services;

public sealed record MaintenanceDeploymentAdmission(
    bool Accepted,
    string State,
    string RunId,
    string? Error = null,
    string? Message = null);

/// <summary>
/// Where the coordinator finds the checkouts and how it launches the desktop handoff. Production derives the roots from the
/// running build and launches the checkout's <c>handoff-staged.ps1</c>; tests pass temporary roots and a fake launcher.
/// </summary>
/// <param name="LaunchHandoff">(repository root, handoff script, request path); completes once the handoff was handed over.</param>
/// <param name="CheckpointPath">The planned-restart checkpoint, null for this process's own.</param>
internal sealed record MaintenanceDeploymentSeams(
    string ComputeRoot,
    string LeafRoot,
    Func<string, string, string, Task>? LaunchHandoff = null,
    string? CheckpointPath = null);

/// <summary>
/// Drains interactive turns inside RedCompute, then hands the already-staged file transaction to
/// an Explorer-owned process. No execution bearer is retained or forwarded to the deployer.
/// </summary>
public sealed class MaintenanceDeploymentCoordinator
{
    private static readonly TimeSpan GracefulDrainTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ForcedDrainTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromMinutes(2);
    private readonly MaintenanceSessionDrain _sessionDrain;
    private readonly Action<string, Guid?> _log;
    private readonly object _gate = new();
    private Func<CancellationToken, Task>? _waitForDeliveryQuiescence;
    private readonly MaintenanceStatus _status;
    private readonly AssetHomeDeployGuard _assetHomes;
    private readonly string _computeRoot;
    private readonly string _leafRoot;
    private readonly Func<string, string, string, Task> _launchHandoff;
    private readonly string? _checkpointPath;

    public MaintenanceDeploymentCoordinator(CapabilityRegistry registry, Action<string, Guid?> log, AssetHomeDeployGuard assetHomes)
        : this(registry, log, GracefulDrainTimeout, ForcedDrainTimeout, DrainPollInterval, assetHomes, null)
    {
    }

    internal MaintenanceDeploymentCoordinator(
        CapabilityRegistry registry,
        Action<string, Guid?> log,
        TimeSpan gracefulDrainTimeout,
        TimeSpan forcedDrainTimeout,
        TimeSpan drainPollInterval,
        AssetHomeDeployGuard assetHomes,
        MaintenanceDeploymentSeams? seams)
    {
        _log = log;
        _assetHomes = assetHomes;
        _computeRoot = seams?.ComputeRoot ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        _leafRoot = seams?.LeafRoot ?? Path.GetFullPath(Path.Combine(_computeRoot, "..", "redleaf"));
        _launchHandoff = seams?.LaunchHandoff ?? LaunchDesktopHandoffAsync;
        _checkpointPath = seams?.CheckpointPath;
        _status = new(ex => _log($"[Maintenance] Status observer failed: {ex.Message}", null));
        _sessionDrain = new MaintenanceSessionDrain(
            registry, log, gracefulDrainTimeout, forcedDrainTimeout, drainPollInterval, count =>
            {
                lock (_gate)
                {
                    var status = _status.Current;
                    if (status.State == "draining") _status.Set(status.State, status.RunId, count);
                }
            });
    }

    public bool IsDraining
    {
        get { return _status.Current.Paused; }
    }

    public MaintenanceStatusSnapshot Status => _status.Current;

    public event Action<MaintenanceStatusSnapshot>? StatusChanged
    {
        add => _status.Changed += value;
        remove => _status.Changed -= value;
    }

    public void AttachInputQueue(SessionInputQueueService inputQueue)
        => _waitForDeliveryQuiescence = inputQueue.WaitForDeliveryQuiescenceAsync;

    internal void AttachDeliveryQuiescence(Func<CancellationToken, Task> waitForDeliveryQuiescence)
        => _waitForDeliveryQuiescence = waitForDeliveryQuiescence;

    public async Task<MaintenanceDeploymentAdmission> ArmAsync(string requestPath, CancellationToken ct)
    {
        var validated = await ValidateRequestAsync(requestPath, _computeRoot, _leafRoot, ct);
        await VerifyPreparedCheckoutAsync(validated, ct);
        // A staged RedLeaf that does not know node asset homes is refused here, before the request is accepted or anything drains.
        if (validated.LeafStageDirectory is { } stage && await _assetHomes.CheckAsync(stage, ct) is { } refusal)
        {
            _log($"[Maintenance] Deployment {validated.RunId} refused ({refusal.Code}): {refusal.Message}", null);
            lock (_gate)
            {
                var current = _status.Current;
                return new(false, current.State, validated.RunId, refusal.Code, refusal.Message);
            }
        }
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var status = _status.Current;
            if (status.Paused)
                return new(false, status.State, status.RunId ?? validated.RunId,
                    $"Deployment {status.RunId} is already {status.State}");
            _status.Set("draining", validated.RunId);
        }

        _ = DrainAndLaunchAsync(validated);
        return new(true, "draining", validated.RunId);
    }

    private async Task DrainAndLaunchAsync(ValidatedRequest request)
    {
        try
        {
            _log($"[Maintenance] Deployment {request.RunId} armed; queue delivery paused while active turns drain", null);
            if (_waitForDeliveryQuiescence is not { } waitForDeliveryQuiescence)
                throw new InvalidOperationException("The durable input queue is not attached");
            var sessions = await _sessionDrain.DrainAsync(waitForDeliveryQuiescence);
            if (request.ComputeSourceRoot is { } computeSourceRoot)
                await AssertComputeDeploymentSourceAsync(request.SourceGuard, computeSourceRoot, CancellationToken.None);
            await VerifyPreparedCheckoutAsync(request, CancellationToken.None);
            // Again at the last moment: an asset may have moved to a node while the turns drained. Nothing after this awaits
            // before the handoff; a refusal cancels without stopping RedCompute (delivery resumes, failure receipt written).
            if (request.LeafStageDirectory is { } stage
                && await _assetHomes.CheckAsync(stage, CancellationToken.None) is { } refusal)
                throw new AssetHomeDeployRefusedException(refusal);
            var checkpoint = new PlannedRestartData(request.RunId, DateTimeOffset.UtcNow, sessions);
            PlannedRestartCheckpoint.Write(checkpoint, _checkpointPath);
            lock (_gate) _status.Set("launching", request.RunId, 0);
            await _launchHandoff(request.RepositoryRoot, request.HandoffScript, request.RequestPath);
            _log($"[Maintenance] Deployment {request.RunId} handed to the Windows desktop", null);
            using var handoffTimeout = new CancellationTokenSource(HandoffTimeout);
            try
            {
                await ObserveHandoffAsync(request, handoffTimeout.Token);
            }
            catch (OperationCanceledException) when (handoffTimeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Desktop deployment handoff did not stop RedCompute within {HandoffTimeout.TotalMinutes:0.##} minutes");
            }
            throw new InvalidOperationException(
                "Desktop handoff returned without stopping the running RedCompute process");
        }
        catch (Exception ex)
        {
            PlannedRestartCheckpoint.Consume(_checkpointPath);
            lock (_gate) _status.Set("failed", request.RunId);
            WriteFailureReceipt(request, ex);
            _log($"[Maintenance] Deployment {request.RunId} cancelled without stopping RedCompute: {ex.Message}", null);
        }
    }

    private static async Task LaunchDesktopHandoffAsync(string repositoryRoot, string handoffScript, string requestPath)
    {
        var start = CreatePowerShellStart(repositoryRoot, handoffScript);
        start.ArgumentList.Add("-RequestPath");
        start.ArgumentList.Add(requestPath);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the desktop deployment handoff");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Desktop deployment handoff exited with code {process.ExitCode}");
    }

    private static ProcessStartInfo CreatePowerShellStart(string workingDirectory, string script)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task AssertComputeDeploymentSourceAsync(string sourceGuard, string repositoryRoot,
        CancellationToken ct)
    {
        var start = CreatePowerShellStart(repositoryRoot, sourceGuard);
        start.ArgumentList.Add("-RepositoryRoot");
        start.ArgumentList.Add(repositoryRoot);
        start.RedirectStandardError = true;

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the RedCompute deployment source check");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HostGit.DefaultTimeout);
        try
        {
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var detail = await error;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"RedCompute deployment source check failed: {detail.Trim()}");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("RedCompute deployment source check timed out");
        }
    }

    private static async Task ObserveHandoffAsync(ValidatedRequest request, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (File.Exists(request.ReceiptPath))
            {
                try
                {
                    using var receipt = JsonDocument.Parse(File.ReadAllText(request.ReceiptPath));
                    var state = receipt.RootElement.TryGetProperty("state", out var value)
                        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (state == "failed")
                    {
                        var error = receipt.RootElement.TryGetProperty("error", out var detail)
                            && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null;
                        throw new InvalidOperationException(error ?? "Desktop deployment failed before restart");
                    }
                }
                catch (JsonException) { }
            }
            await Task.Delay(250, ct);
        }
    }

    private static void WriteFailureReceipt(ValidatedRequest request, Exception exception)
    {
        try
        {
            var receipt = JsonSerializer.Serialize(new
            {
                runId = request.RunId,
                state = "failed",
                phase = "maintenance-coordinator",
                success = false,
                updatedAt = DateTimeOffset.Now,
                error = exception.Message,
                code = (exception as AssetHomeDeployRefusedException)?.Refusal.Code,
            }, new JsonSerializerOptions { WriteIndented = true });
            DurableFile.WriteAllText(request.ReceiptPath, receipt);
        }
        catch
        {
            // Preserve the original deployment failure. Logging still reports it even if the
            // terminal receipt cannot be written.
        }
    }

    public DeploymentVerificationState ReadVerificationTarget(DeploymentVerificationTarget target)
        => DeploymentVerification.Read(target, _computeRoot, _leafRoot);

    private static async Task<ValidatedRequest> ValidateRequestAsync(string requestPath, string computeRoot, string leafRoot,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestPath))
            throw new ArgumentException("requestPath is required", nameof(requestPath));

        var fullRequestPath = Path.GetFullPath(requestPath);
        var computeReceiptRoot = Path.Combine(computeRoot,
            "src", "RedCompute.App", "bin", "Release", ".rebuild-receipts");
        var leafReceiptRoot = Path.Combine(leafRoot,
            "src", "RedLeaf.App", "bin", "Release", ".rebuild-receipts");
        var isComputeRequest = IsWithin(fullRequestPath, computeReceiptRoot);
        var isLeafRequest = IsWithin(fullRequestPath, leafReceiptRoot);
        if (!isComputeRequest && !isLeafRequest)
            throw new InvalidOperationException("Deployment request is outside the rebuild receipt roots");

        var sourceGuard = Path.Combine(computeRoot, "scripts", "assert-deployment-source.ps1");
        string? computeSourceRoot = null;
        if (isComputeRequest)
        {
            computeSourceRoot = computeRoot;
            await AssertComputeDeploymentSourceAsync(sourceGuard, computeSourceRoot, ct);
        }

        if (!File.Exists(fullRequestPath))
            throw new InvalidOperationException(
                "Deployment request must be an existing RedCompute or RedLeaf rebuild receipt request");

        using var document = JsonDocument.Parse(File.ReadAllText(fullRequestPath));
        if (isLeafRequest && document.RootElement.TryGetProperty("computeRoot", out var computeSource)
            && computeSource.ValueKind != JsonValueKind.Null)
        {
            computeSourceRoot = Path.GetFullPath(computeSource.GetString()
                ?? throw new InvalidOperationException("Invalid RedCompute source in the RedLeaf deployment request"), leafRoot);
            await AssertComputeDeploymentSourceAsync(sourceGuard, computeSourceRoot, ct);
        }

        var runId = document.RootElement.TryGetProperty("runId", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var prefix = isComputeRequest ? "redcompute" : "redleaf";
        if (string.IsNullOrWhiteSpace(runId)
            || Path.GetFileName(fullRequestPath) != $"{prefix}-rebuild-{runId}.request.json")
            throw new InvalidOperationException("Deployment request identity does not match its filename");

        var receiptPath = document.RootElement.TryGetProperty("receiptPath", out var receipt)
            && receipt.ValueKind == JsonValueKind.String ? receipt.GetString() : null;
        var owningReceiptRoot = isComputeRequest ? computeReceiptRoot : leafReceiptRoot;
        if (string.IsNullOrWhiteSpace(receiptPath)
            || !IsWithin(Path.GetFullPath(receiptPath), owningReceiptRoot))
            throw new InvalidOperationException("Deployment receipt path is outside the owning rebuild receipt root");

        var repositoryRoot = isComputeRequest ? computeRoot : leafRoot;
        var handoffScript = Path.Combine(repositoryRoot, "handoff-staged.ps1");
        if (!File.Exists(handoffScript))
            throw new FileNotFoundException("Desktop handoff script is missing", handoffScript);

        // The RedLeaf stage the deployer promotes (deploy-staged.ps1 resolves it the same way). Null for a compute-only or
        // plugin-only request: the asset-home guard has nothing to check then.
        string? leafStageDirectory = null;
        if (isLeafRequest && document.RootElement.TryGetProperty("leafStageDirectory", out var leafStage)
            && leafStage.ValueKind != JsonValueKind.Null)
        {
            if (leafStage.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(leafStage.GetString()))
                throw new InvalidOperationException("Invalid RedLeaf stage in the RedLeaf deployment request");
            leafStageDirectory = Path.GetFullPath(leafStage.GetString()!, leafRoot);
        }

        string? preparedCommit = null;
        if (document.RootElement.TryGetProperty("preparedSourceCommit", out var source))
        {
            if (!isComputeRequest || source.ValueKind != JsonValueKind.String
                || source.GetString() is not { Length: 40 or 64 } commit || !commit.All(Uri.IsHexDigit))
                throw new InvalidOperationException("Invalid source commit for the prepared RedCompute stage");
            preparedCommit = commit;
        }
        return new(fullRequestPath, Path.GetFullPath(receiptPath), runId, repositoryRoot, handoffScript, preparedCommit,
            sourceGuard, computeSourceRoot, leafStageDirectory);
    }

    private static async Task VerifyPreparedCheckoutAsync(ValidatedRequest request, CancellationToken ct)
    {
        if (request.PreparedSourceCommit is not { } commit) return;
        if (File.Exists(request.ReceiptPath))
            throw new InvalidOperationException("This prepared deployment already has a receipt");
        var head = await HostGit.RunAsync(LocalExecutionHost.Shared, request.RepositoryRoot,
            ["rev-parse", "--verify", "HEAD"], ct);
        if (!PreparedSourceMatches(commit, head))
            throw new InvalidOperationException("Prepared RedCompute stage no longer matches the canonical checkout. Stage it again.");
    }

    internal static bool PreparedSourceMatches(string commit, IReadOnlyList<string>? head)
        => head is { Count: 1 } && head[0] == commit;

    private static bool IsWithin(string path, string directory)
        => path.StartsWith(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private sealed record ValidatedRequest(
        string RequestPath,
        string ReceiptPath,
        string RunId,
        string RepositoryRoot,
        string HandoffScript,
        string? PreparedSourceCommit,
        string SourceGuard,
        string? ComputeSourceRoot,
        string? LeafStageDirectory);
}
