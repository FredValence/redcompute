using System.IO;
using System.Text;
using RedBamboo.AppHost.Logging;
using RedCompute.App.Data;
using RedCompute.App.Services;
using RedCompute.App.Services.Hardware;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.App.Api;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App;

// RedCompute is a headless child service of the Leaf kernel: the kernel spawns it,
// health-checks /ping, proxies its API at /compute/*, and owns the one tray icon, the
// one tunnel, and the one autostart entry. This process just runs GPU/AI/media work.
//
// The lifecycle lives here, independent of any UI framework. On Windows the WPF App
// drives it from OnStartup/OnExit; elsewhere Program.Main drives it and maps SIGINT and
// SIGTERM to the same shutdown sequence.
public static class RedComputeHost
{
    /// <summary>Exit code of a second instance, so the kernel's process monitor can tell it apart from a crash.</summary>
    public const int SecondInstanceExitCode = 64;

    private static (int Workers, int CompletionPorts) _threadPoolFloor;
    private static readonly SemaphoreSlim ProviderRefreshGate = new(1, 1);
    private static CancellationTokenSource? _relayCts;
    private static RelayServer? _relayServer;
    private static KernelPlacementClient? _kernelPlacement;

    public static SqliteLogPersistence LogPersistence { get; } = new();
    public static LogService LogService { get; } = new(new LogServiceOptions
    {
        Source = "redcompute",
        BufferCapacity = 4096,
        Persistence = LogPersistence,
    });
    public static FileLogger FileLogger { get; } = FileLogger.ForDirectory(ComputeStorage.Current.Logs);
    public static LoggingService Logger { get; private set; } = null!;
    public static ConfigManager ConfigManager { get; } = new();
    public static CapabilityRegistry Registry { get; } = new();
    public static ProviderDiscovery ProviderDiscovery { get; private set; } = null!;
    public static CapabilityManifestLoader ManifestLoader { get; } = new();
    public static JobTrackingService JobTracker { get; } = new();
    public static HardwareMonitorService HardwareMonitor { get; } = new();
    /// <summary>
    /// What voice session providers use to call stt and tts (<c>IVoiceCapabilityCalls</c>). Handed to plugins with the
    /// provider services and used when they call, not when they are built: the providers exist before the node
    /// registry and the voice sessions do.
    /// </summary>
    public static CapabilityInvoker CapabilityInvoker { get; } = new(JobTracker, (message, jobId) => Log(message, jobId),
        JobApiResponse.OutputDirectory,
        (jobId, data, contentType) => GenericCapabilityEndpoints.StoreOutput(JobApiResponse.OutputDirectory, jobId, data, contentType),
        jobId => GenericCapabilityEndpoints.RecordJobCost(JobTracker, jobId, Nodes), Registry);
    /// <summary>The computers RedCompute runs work on: node zero, this machine (Phase 1).</summary>
    public static NodeRegistry Nodes { get; private set; } = null!;
    public static ProviderConfigService ProviderConfig { get; private set; } = null!;
    public static QualityModeService QualityModes { get; private set; } = null!;
    /// <summary>Created with the node registry: its gates are keyed by node-qualified accelerator ids.</summary>
    public static AcceleratorAdmissionCoordinator AcceleratorAdmission { get; private set; } = null!;

    /// <summary>
    /// Raises the thread-pool floor and admits this process as the single instance. Returns null when
    /// another RedCompute already holds the admission; the caller then exits with
    /// <see cref="SecondInstanceExitCode"/>.
    /// </summary>
    internal static HostInstance? TryEnterSingleInstance()
    {
        _threadPoolFloor = ThreadPoolFloor.Ensure();

        var instance = HostInstance.TryEnter(HostInstance.RedComputeName);
        // Headless: no message box.
        if (instance is null) Console.Error.WriteLine("RedCompute is already running — exiting.");
        return instance;
    }

    public static async Task StartAsync(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        // A move the kernel described: rewrite the stored paths before anything opens these stores.
        // Console only until the logger exists, so the rebase cannot open redcompute.db itself.
        var rebase = RedCompute.App.Rebase.StoredPathRebase.Run(
            ComputeStorage.Current, StorageStartupCheck.PendingRebase,
            message => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}"));

        if (StorageStartupCheck.PendingRebase?.MoveId is not null && rebase.State != RedCompute.App.Rebase.RebaseStates.Completed)
            throw new RedCompute.Core.Storage.RebaseMapException("Imported Leaf job paths could not be prepared. Retry before starting Compute.");

        InitializeDatabase();

        FileLogger.AttachTo(LogService);
        Logger = new LoggingService(LogService, () => ConfigManager.Config.LogLevel);

        ConfigManager.Load();
        ApplyCliArgs(args);
        Log("[App] Configuration loaded");
        if (RedCompute.Core.Storage.ComputeStorage.Current.IsRelocated)
            Log($"[App] Data root: {RedCompute.Core.Storage.ComputeStorage.Current.DataRoot} ({RedCompute.Core.Storage.ComputeStorage.DataRootVariable})");
        if (StorageStartupCheck.PendingRebase is not null)
            Log($"[App] Storage rebase generation {rebase.Generation}: {rebase.State}"
                + (rebase.State == RedCompute.App.Rebase.RebaseStates.Failed
                    ? " (" + string.Join("; ", rebase.Owners.Where(o => o.Error is not null).Select(o => $"{o.Owner}: {o.Error}")) + ")"
                    : ""));
        Log($"[App] Thread pool minimum: {_threadPoolFloor.Workers} workers, {_threadPoolFloor.CompletionPorts} completion ports");

        ProviderConfig = new ProviderConfigService(ConfigManager.Config, (msg, _) => Log(msg));
        await ProviderConfig.ImportLegacyApiKeysAsync();
        await ProviderConfig.InitialSyncAsync();
        ProviderConfig.ApplyToConfig(ConfigManager.Config);
        var vaultedProviderKeys = ProviderConfig.GetVaultedConfigProviderCoordinates(ConfigManager.Config);
        foreach (var coordinate in vaultedProviderKeys)
            ConfigManager.MarkApiKeyVaulted(coordinate.CapabilitySlug, coordinate.ProviderName);
        if (vaultedProviderKeys.Count > 0)
            ConfigManager.Save();
        Log("[App] Provider entities synced");

        // Construct the shared resolver before provider plugins so provider-owned internal
        // inference can resolve entity-backed tiers. RelayServer loads its authoritative
        // RedLeaf/cache snapshot before accepting requests.
        QualityModes = new QualityModeService(
            ConfigManager.Config, (msg, jobId) => Log(msg, jobId), ProviderConfig);

        DefenderExclusionService.EnsureExclusions(s => Log(s));

        // Docker is started on demand by the session endpoints when a request actually asks
        // for a container. This flag only forces the daemon up front, to trade a slower boot
        // for a faster first containerised session.
        if (ConfigManager.Config.AutoStartDocker)
            _ = DetachedWork.Start(() => DockerDesktopService.EnsureRunningAsync(s => Log(s)));

        var plannedRestart = PlannedRestartCheckpoint.LoadForStartup(log: message => Log(message));
        var recovered = JobTracker.RecoverOrphanedJobs(PlannedRestartCheckpoint.JobIds());
        if (recovered > 0)
            Log($"[App] Marked {recovered} orphaned job(s) as failed (interrupted by restart)");
        if (plannedRestart is not null)
            Log($"[App] Recovering {plannedRestart.Sessions.Count} session(s) from planned restart {plannedRestart.RunId}");

        // Node identity before any provider exists: work is attributed to this node from the start.
        Nodes = NodeRegistry.Open(NodeIdentityStore.DefaultDirectory, RedComputeServiceDescriptor.AppVersion, s => Log(s),
            ComputeStorage.Current.RemoteNodes, ComputeStorage.Current.NodeTrust);
        Log($"[App] Node zero: {Nodes.LocalNodeId} ({Nodes.Local.MachineName})");
        JobTracker.StampNodeId = Nodes.StampNodeId;
        HardwareMonitor.NodeId = Nodes.LocalNodeId;
        AcceleratorAdmission = new AcceleratorAdmissionCoordinator(message => Log(message), Nodes.LocalNodeId);

        ProviderDiscovery = new ProviderDiscovery(s => Log(s));
        ProviderDiscovery.ScanAssemblies();
        InitializeCapabilities();
        HardwareMonitor.Start(Registry, Nodes.LocalHost);
        await StartRelayServer();
        _ = DetachedWork.Start(ProbeRunningBackends);
        _ = DetachedWork.Start(() => Registry.WarmProvidersAsync(message => Log(message)));
    }

    public static async Task StopAsync()
    {
        HardwareMonitor.Dispose();
        _relayCts?.Cancel();
        await Registry.StopAll(SessionStopReasons.OrphanedOnRestart);
        if (_relayServer != null)
            await _relayServer.StopAsync();
        Logger.Dispose();
        LogPersistence.Dispose();
        await FileLogger.DisposeAsync();
    }

    private static void InitializeDatabase()
    {
        try
        {
            using var db = new RedComputeDbContext();
            db.Database.EnsureCreated();
            db.MigrateSchema();
            if (db.NodeIdColumnAddedIn is { } added)
                Log($"[App] Added Jobs.NodeId in {added.TotalMilliseconds:0.#} ms");
            if (db.JobListIndexBuiltIn is { } built)
                Log($"[App] Built the job list index {RedComputeDbContext.JobListIndex} in {built.TotalMilliseconds:0} ms");
            Log("[App] Database initialized");
        }
        catch (Exception ex)
        {
            Log($"[App] Database error: {ex.Message}");
        }
    }

    /// <summary>The services node zero's providers are constructed with (<see cref="InitializeCapabilities"/>).</summary>
    private static object?[] _providerServices = [];

    /// <summary>
    /// A remote node's provider (Phase 4 P7, design 3.1): built exactly as node zero's, by type through
    /// <see cref="ProviderDiscovery"/>, with that node's execution host and accelerator admission in place of node
    /// zero's (<see cref="RemoteProviderCreation"/>, which throws rather than build one over this machine's host).
    /// </summary>
    private static IPluginProvider? CreateRemoteProvider(string providerType, ProviderConfig config, string capabilitySlug,
        IExecutionHost host, IAcceleratorAdmissionCoordinator? admission)
        => RemoteProviderCreation.Create(ProviderDiscovery, _providerServices, Nodes.LocalHost.Network, providerType, config,
            capabilitySlug, host, admission, message => Log(message));

    private static void InitializeCapabilities()
    {
        var config = ConfigManager.Config;
        _kernelPlacement = new KernelPlacementClient(config.RedLeafUrl, BadgeSigning.Shared);

        var extraServices = new object?[]
        {
            (IJobTracker)JobTracker,
            (IVoiceCapabilityCalls)CapabilityInvoker,
            (IProviderQualityModeResolver)QualityModes,
            (Func<string, ProviderConfig?>)ProviderConfig.ResolveSharedOpenCodeProfile,
            (IAcceleratorAdmissionCoordinator)AcceleratorAdmission,
            (Action<string, Guid?>)((msg, jobId) => Log(msg, jobId)),
            (IExecutionHost)Nodes.LocalHost,
            (INodeRegistry)Nodes,
            _kernelPlacement,
        };
        _providerServices = extraServices;

        foreach (var (slug, capConfig) in config.Capabilities)
        {
            var definition = ManifestLoader.Load(slug, capConfig);

            var providers = new Dictionary<string, IBackendProvider>();
            foreach (var (providerName, providerConfig) in capConfig.Providers)
            {
                var provider = ProviderDiscovery.Create(providerConfig.Type, providerConfig, slug, s => Log(s), extraServices);
                if (provider != null)
                    providers[providerName] = provider;
                else
                    Log($"[App] Warning: provider type '{providerConfig.Type}' not found for {slug}/{providerName}");
            }

            Registry.Register(slug, definition, capConfig, providers, capConfig.ActiveProvider);
            var names = providers.Count > 0 ? string.Join(", ", providers.Keys) : "none";
            Log($"[App] Registered capability: {slug} (providers: {names}, default: {capConfig.ActiveProvider ?? "none"})");
        }

        // Workflow execution is admitted and audited by RedCompute but performed by
        // RedLeaf's trusted visual-graph worker. It is a capability without a provider.
        if (Registry.Get("workflow") == null)
        {
            var workflowConfig = new CapabilityConfig();
            var workflow = ManifestLoader.Load("workflow", workflowConfig);
            workflow.ExecutionMode = CapabilityExecutionMode.External;
            workflow.WorkerDisplayName ??= "RedLeaf Workflow Engine";
            Registry.Register("workflow", workflow, workflowConfig, [], null);
            Log("[App] Registered external capability: workflow (worker: RedLeaf Workflow Engine)");
        }
    }

    public static async Task<int> RefreshProviderSecretsAsync(CancellationToken ct = default)
    {
        await ProviderRefreshGate.WaitAsync(ct);
        try
        {
            // RedLeaf starts Compute before extension seeds are materialized. Retry the
            // one-way import here so providers introduced during plugin startup (for
            // example Suno) cannot leave a legacy config key stranded indefinitely.
            await ProviderConfig.ImportLegacyApiKeysAsync(ct);

            var before = ConfigManager.Config.Capabilities
                .SelectMany(capability => capability.Value.Providers.Select(provider => new
                {
                    Coordinate = ConfigManager.ApiKeyCoordinate(capability.Key, provider.Key),
                    provider.Value.ApiKey,
                }))
                .ToDictionary(item => item.Coordinate, item => item.ApiKey,
                    StringComparer.OrdinalIgnoreCase);

            await ProviderConfig.RefreshAsync(ct);
            ProviderConfig.ApplyToConfig(ConfigManager.Config);
            foreach (var coordinate in ProviderConfig.GetVaultedConfigProviderCoordinates(ConfigManager.Config))
                ConfigManager.MarkApiKeyVaulted(coordinate.CapabilitySlug, coordinate.ProviderName);

            // Persist immediately after an authenticated vault refresh. The runtime keeps
            // hydrated keys in memory, while serialization removes every coordinate now
            // owned by RedLeaf. Without this save, a successful late startup refresh leaves
            // legacy plaintext stranded on disk until an unrelated settings write.
            ConfigManager.Save();

            var changed = new List<(string Capability, string Provider)>();
            var antigravityCatalogueChanged = false;
            foreach (var (capabilitySlug, capability) in ConfigManager.Config.Capabilities)
            {
                var registered = Registry.Get(capabilitySlug);
                if (registered is null || !capability.Providers.TryGetValue("antigravity-api", out var antigravity)
                    || antigravity.Extra?.GetValueOrDefault("credential_routing")?.ToString() != "unified"
                    || capability.Providers.ContainsKey("antigravity-personal"))
                    continue;

                if (registered.Providers.TryGetValue("antigravity-personal", out var legacy))
                {
                    await legacy.StopAsync();
                    await legacy.DisposeAsync();
                    registered.Providers.Remove("antigravity-personal");
                }
                else if (registered.Providers.ContainsKey("antigravity-api"))
                    continue;

                changed.Add((capabilitySlug, "antigravity-api"));
                antigravityCatalogueChanged = true;
            }

            foreach (var (capabilitySlug, capability) in ConfigManager.Config.Capabilities)
            foreach (var (providerName, providerConfig) in capability.Providers)
            {
                var coordinate = ConfigManager.ApiKeyCoordinate(capabilitySlug, providerName);
                before.TryGetValue(coordinate, out var previous);
                if (!string.Equals(previous, providerConfig.ApiKey, StringComparison.Ordinal))
                    changed.Add((capabilitySlug, providerName));
            }

            var extraServices = new object?[]
            {
                (IJobTracker)JobTracker,
                (IVoiceCapabilityCalls)CapabilityInvoker,
                (IProviderQualityModeResolver)QualityModes,
                (Func<string, ProviderConfig?>)ProviderConfig.ResolveSharedOpenCodeProfile,
                (IAcceleratorAdmissionCoordinator)AcceleratorAdmission,
                (Action<string, Guid?>)((message, jobId) => Log(message, jobId)),
                (IExecutionHost)Nodes.LocalHost,
                (INodeRegistry)Nodes,
                _kernelPlacement,
            };
            foreach (var (capabilitySlug, providerName) in changed.Distinct())
            {
                var entry = Registry.Get(capabilitySlug);
                if (entry == null
                    || !entry.Config.Providers.TryGetValue(providerName, out var providerConfig))
                    continue;

                // Antigravity recovers resident process identities from its local session store.
                // Close the old instance before a replacement inspects the same store.
                if (providerConfig.Type == "Antigravity" && entry.Providers.TryGetValue(providerName, out var previousAntigravity))
                {
                    await previousAntigravity.StopAsync();
                    await previousAntigravity.DisposeAsync();
                    entry.Providers.Remove(providerName);
                }
                var replacement = ProviderDiscovery.Create(
                    providerConfig.Type, providerConfig, capabilitySlug, message => Log(message), extraServices);
                if (replacement == null) continue;
                if (entry.Providers.TryGetValue(providerName, out var previousProvider))
                {
                    try
                    {
                        await previousProvider.StopAsync();
                        await previousProvider.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        Log($"[ProviderConfig] Could not cleanly stop {capabilitySlug}/{providerName}: {ex.Message}");
                    }
                }
                entry.Providers[providerName] = replacement;
                if (replacement is IProviderWarmup warmup)
                    _ = DetachedWork.Start(() => CapabilityRegistry.WarmAsync([warmup], message => Log(message)));
                if (entry.DefaultProviderName == providerName && !entry.IsManuallyDisabled)
                {
                    try { await replacement.StartAsync(); }
                    catch (Exception ex)
                    {
                        Log($"[ProviderConfig] Could not start refreshed {capabilitySlug}/{providerName}: {ex.Message}");
                    }
                }
            }

            // A plugin restart can keep this Compute process and its old quality snapshot.
            if (antigravityCatalogueChanged)
                await QualityModes.RefreshAsync(ct);

            return changed.Count;
        }
        finally
        {
            ProviderRefreshGate.Release();
        }
    }

    private static async Task ProbeRunningBackends()
    {
        var tasks = new List<Task>();
        foreach (var (slug, entry) in Registry.Capabilities)
        {
            if (entry.ActiveProvider == null) continue;
            tasks.Add(StartCapability(slug, entry));
        }
        await Task.WhenAll(tasks);
        PlannedRestartCheckpoint.Consume();
    }

    private static async Task StartCapability(string slug, CapabilityEntry entry)
    {
        try
        {
            var started = await entry.ActiveProvider!.StartAsync();
            if (started)
                Log($"[App] Backend started for: {slug}");
        }
        catch (Exception ex)
        {
            Log($"[App] Start failed for {slug}: {ex.Message}");
        }
    }

    private static async Task StartRelayServer()
    {
        _relayCts = new CancellationTokenSource();
        _relayServer = new RelayServer(ConfigManager.Config, Registry, JobTracker, Logger,
            ConfigManager, HardwareMonitor, ProviderConfig, QualityModes,
            (msg, jobId) => Log(msg, jobId), Nodes)
        {
            RemoteProviders = CreateRemoteProvider,
            AcceleratorAdmission = AcceleratorAdmission,
        };

        try
        {
            await _relayServer.StartAsync(_relayCts.Token);
        }
        catch (Exception ex)
        {
            Log($"[App] Failed to start relay: {ex.Message}");
        }
    }

    private static void ApplyCliArgs(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--port":
                    if (int.TryParse(args[i + 1], out var port))
                        ConfigManager.Config.ApiPort = port;
                    i++;
                    break;
                case "--redleaf-url":
                    ConfigManager.Config.RedLeafUrl = args[i + 1];
                    i++;
                    break;
            }
        }
    }

    public static void Log(string message, Guid? jobId = null)
    {
        if (Logger != null)
        {
            Logger.Log(message, jobId);
        }
        else
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }
    }
}
