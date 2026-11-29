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
    string? Error = null);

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
    private SessionInputQueueService? _inputQueue;
    private readonly MaintenanceStatus _status;

    public MaintenanceDeploymentCoordinator(CapabilityRegistry registry, Action<string, Guid?> log)
        : this(registry, log, GracefulDrainTimeout, ForcedDrainTimeout, DrainPollInterval)
    {
    }

    internal MaintenanceDeploymentCoordinator(
        CapabilityRegistry registry,
        Action<string, Guid?> log,
        TimeSpan gracefulDrainTimeout,
        TimeSpan forcedDrainTimeout,
        TimeSpan drainPollInterval)
    {
        _log = log;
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
        => _inputQueue = inputQueue;

    public async Task<MaintenanceDeploymentAdmission> ArmAsync(string requestPath, CancellationToken ct)
    {
        var validated = await ValidateRequestAsync(requestPath, ct);
        await VerifyPreparedCheckoutAsync(validated, ct);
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
            if (_inputQueue is null)
                throw new InvalidOperationException("The durable input queue is not attached");
            var sessions = await _sessionDrain.DrainAsync(_inputQueue.WaitForDeliveryQuiescenceAsync);
            if (request.ComputeSourceRoot is { } computeSourceRoot)
                await AssertComputeDeploymentSourceAsync(request.SourceGuard, computeSourceRoot, CancellationToken.None);
            await VerifyPreparedCheckoutAsync(request, CancellationToken.None);
            var checkpoint = new PlannedRestartData(request.RunId, DateTimeOffset.UtcNow, sessions);
            PlannedRestartCheckpoint.Write(checkpoint);
            lock (_gate) _status.Set("launching", request.RunId, 0);
            await LaunchDesktopHandoffAsync(request);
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
            PlannedRestartCheckpoint.Consume();
            lock (_gate) _status.Set("failed", request.RunId);
            WriteFailureReceipt(request, ex);
            _log($"[Maintenance] Deployment {request.RunId} cancelled without stopping RedCompute: {ex.Message}", null);
        }
    }

    private static async Task LaunchDesktopHandoffAsync(ValidatedRequest request)
    {
        var start = CreatePowerShellStart(request.RepositoryRoot, request.HandoffScript);
        start.ArgumentList.Add("-RequestPath");
        start.ArgumentList.Add(request.RequestPath);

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
    {
        var computeRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var leafRoot = Path.GetFullPath(Path.Combine(computeRoot, "..", "redleaf"));
        return DeploymentVerification.Read(target, computeRoot, leafRoot);
    }

    private static async Task<ValidatedRequest> ValidateRequestAsync(string requestPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requestPath))
            throw new ArgumentException("requestPath is required", nameof(requestPath));

        var fullRequestPath = Path.GetFullPath(requestPath);
        var computeRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", ".."));
        var leafRoot = Path.GetFullPath(Path.Combine(computeRoot, "..", "redleaf"));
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

        string? preparedCommit = null;
        if (document.RootElement.TryGetProperty("preparedSourceCommit", out var source))
        {
            if (!isComputeRequest || source.ValueKind != JsonValueKind.String
                || source.GetString() is not { Length: 40 or 64 } commit || !commit.All(Uri.IsHexDigit))
                throw new InvalidOperationException("Invalid source commit for the prepared RedCompute stage");
            preparedCommit = commit;
        }
        return new(fullRequestPath, Path.GetFullPath(receiptPath), runId, repositoryRoot, handoffScript, preparedCommit,
            sourceGuard, computeSourceRoot);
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
        string? ComputeSourceRoot);
}
