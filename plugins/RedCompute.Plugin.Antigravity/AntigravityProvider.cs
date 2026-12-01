using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Core.Discovery;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AntigravityProvider : IPluginProvider, IPluginEventSource, ISessionProvider,
    ISessionInferenceSettings, ISessionPersonInputPolicy, IIdleSessionParkingProvider
{
    internal const string Id = "antigravity";
    private static readonly Uri GeminiEndpoint = new("https://generativelanguage.googleapis.com");
    internal const string Personal = "oauth-personal";
    internal const string ApiKey = "gemini-api-key";
    internal const string Cloud = "agent-platform";
    internal const string DefaultEntity = "antigravity-api";
    internal const string LegacyPersonalEntity = "antigravity-personal";
    internal const string Automatic = "automatic";
    internal const string DirectRequired = "Open this session yourself using the Google sign-in that started it.";
    internal const string KeyRequired = "Add a Gemini API key in Antigravity settings.";
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly IReadOnlyList<string> Levels = [SessionAccessLevels.Ask];

    private readonly ProviderConfig _config;
    private readonly IJobTracker _jobs;
    private readonly IExecutionHost _host;
    private readonly string? _nodeId;
    private readonly string _storage;
    private readonly string _profile;
    private readonly bool _isLegacyPersonal;
    private readonly AntigravitySessionStore _store;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Action<string, Guid?> _log;
    private readonly ConcurrentDictionary<string, SessionInferenceModel[]> _catalogs = new();

    public AntigravityProvider(ProviderConfig config, string capabilitySlug, IJobTracker jobTracker,
        Action<string, Guid?> log, INodeRegistry? nodes = null)
        : this(config, capabilitySlug, jobTracker, log, LocalExecutionHost.Shared,
            ComputeStorage.Current.PluginDirectory(Id), nodes?.StampNodeId) { }

    internal AntigravityProvider(ProviderConfig config, string capabilitySlug, IJobTracker jobs,
        Action<string, Guid?> log, IExecutionHost host, string storage, string? nodeId = null)
    {
        _config = config;
        _jobs = jobs;
        _host = host;
        _nodeId = nodeId;
        _log = log;
        CapabilitySlug = capabilitySlug;
        _storage = storage;
        _profile = ProfileFor(config.EntitySlug ?? Id);
        _isLegacyPersonal = config.EntitySlug == LegacyPersonalEntity;
        _host.Files.CreateDirectory(_host.Path(storage));
        var legacyPath = Path.Combine(storage, $"{ProfileFor(LegacyPersonalEntity)}.db");
        _store = new AntigravitySessionStore(Path.Combine(storage, $"{_profile}.db"),
            config.EntitySlug == DefaultEntity && IsUnified && _host.Files.FileExists(_host.Path(legacyPath))
                ? new AntigravitySessionStore(legacyPath)
                : null);
        foreach (var saved in _store.List().Where(saved => IsRunning(saved.Info.Status)))
        {
            if (saved.ProcessId is { } pid && saved.ProcessStarted is > 0)
                _host.Processes.KillIdentity(pid, saved.ProcessStarted.Value, Id);
            var reason = PlannedRestartCheckpoint.ContainsSession(ProviderId, saved.Info.Id)
                ? "maintenance_restart" : "orphaned_on_restart";
            var closed = Stopped(saved, reason);
            var parts = LostTurn(saved);
            closed.Info.MessageCount += parts.Count;
            _store.Save(closed, parts);
            SuiteMirror.WhenInstalled(() => _store.Publish(closed, parts));
        }
    }

    public static string ProviderTypeName => "Antigravity";
    public string ProviderType => ProviderTypeName;
    public string Name => ProviderTypeName;
    public string CapabilitySlug { get; }
    public string DisplayName => ProviderTypeName;
    public string ProviderId => "antigravity";
    public string ProviderDisplayName => _config.DisplayName ?? DisplayName;
    public TimeSpan HealthCheckInterval => TimeSpan.FromSeconds(30);
    public bool IsProxy => false;
    public bool SupportsProgress => false;
    public bool SupportsRerun => false;
    public Dictionary<string, ParameterSchema> InputParameters => [];
    public ReturnSchema OutputSchema => new() { ContentType = "application/json" };
    public SessionCapabilities Capabilities => SessionCapabilities.PersistentSessions | SessionCapabilities.SendMessage
        | SessionCapabilities.Resume | SessionCapabilities.Interrupt | SessionCapabilities.PermissionMode;
    public IReadOnlyList<string> SupportedAccessLevels => Levels;
    public string? LastStartError { get; private set; }
    public string? LastStartErrorCode { get; private set; }
    public event Action<string, UnifiedStreamEvent>? SessionStreamEvent;
    public event Action<string, object>? PluginEvent;

    public Task<bool> StartAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task StopAsync(CancellationToken ct = default) => StopAllAsync();
    public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default)
        => Task.FromResult(ResolveCli() is null ? BackendStatus.Unsupported : BackendStatus.Running);
    public string? StatusDetail => ResolveCli() is null ? "Could not find the official Antigravity CLI (agy)." : null;
    public string? GetProxyTargetUrl() => null;
    public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default) => Task.FromResult<JobResult?>(null);
    public async ValueTask DisposeAsync() => await StopAllAsync();
    public bool SendAnswer(string sessionId, string answer) => false;
    public void CancelExecution(string key) { }
    public Task<SessionExecuteResult> ExecuteAsync(string prompt, string? workingDir, string? model, int timeout,
        CancellationToken ct, string? streamKey = null, Dictionary<string, string>? env = null,
        Dictionary<string, object?>? providerParams = null) => throw new NotSupportedException();
    public Task<SessionGenerateResult> GenerateAsync(string? model, string? system, string messagesJson,
        int maxTokens, CancellationToken ct, string? effort = null, int? timeout = null) => throw new NotSupportedException();

    private string? Setting(string key)
        => _config.Extra?.GetValueOrDefault(key) switch
        {
            string value => value,
            JsonElement { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => null,
        };

    private string? ResolveCli()
    {
        bool Exists(string candidate) => _host.Files.FileExists(_host.Path(candidate));
        if (Setting("cli_path") is { } configured)
            return Path.IsPathFullyQualified(configured) && Exists(configured) ? configured : null;

        var name = _host.Platform.IsWindows ? "agy.exe" : "agy";
        var home = _host.Platform.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var native = _host.Platform.IsWindows
            ? _host.PathRules.Combine(_host.Platform.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", name)
            : _host.PathRules.Combine(home, ".local", "bin", name);
        if (Exists(native)) return native;
        return (_host.Platform.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => _host.PathRules.Combine(dir.Trim().Trim('"'), name))
            .FirstOrDefault(candidate => Path.IsPathFullyQualified(candidate) && Exists(candidate));
    }

    public bool AllowsInput(string sessionId, JobProvenance provenance)
    {
        var saved = _store.Get(sessionId);
        return saved is not null && (saved.AuthMode != Personal || AllowsPersonalInput(saved, provenance));
    }

    public async Task<UnifiedSessionInfo?> StartSessionAsync(string projectPath, string? model,
        string? userId, string? userName, string? userAvatarUrl, string? effort, string? endpointUrl,
        string? apiKey, int? thinkingBudget, string? qualityTier, string? providerEntity, Guid? repositoryId,
        JobProvenance provenance, string? scratchDirectory = null, bool confidential = false)
        => await StartSessionAsync(projectPath, model, userId, userName, userAvatarUrl, effort, endpointUrl,
            apiKey, thinkingBudget, qualityTier, providerEntity, repositoryId, provenance, scratchDirectory, confidential, null);

    public async Task<UnifiedSessionInfo?> StartSessionAsync(string projectPath, string? model,
        string? userId, string? userName, string? userAvatarUrl, string? effort, string? endpointUrl,
        string? apiKey, int? thinkingBudget, string? qualityTier, string? providerEntity, Guid? repositoryId,
        JobProvenance provenance, string? scratchDirectory, bool confidential, string? developerInstructions)
    {
        var access = SessionAccessScope.Current ?? new SessionAccessState(SessionAccessLevels.Ask);

        if (access.AccessLevel != SessionAccessLevels.Ask && access.AccessLevel is not null)
            return Refused("Antigravity requires Leaf's Ask access level.", "unsupported_access_level");
        if (!_host.Files.DirectoryExists(_host.Path(projectPath)))
            return Refused("The Antigravity working directory is unavailable.", SessionStopReasons.ProjectPathMissing);

        var info = new UnifiedSessionInfo
        {
            Id = Guid.NewGuid().ToString("N")[..12], Provider = Id, ProviderEntity = providerEntity ?? _config.EntitySlug,
            ProjectPath = projectPath, ProjectName = Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath)),
            RepositoryId = repositoryId, StartedAt = DateTimeOffset.UtcNow, Status = SessionStatus.Idle,
            UserId = userId, UserName = userName, UserAvatarUrl = userAvatarUrl, Confidential = confidential,
            OwnerAgentId = provenance.Actor.Kind == "agent" ? provenance.Actor.EntityId : null,
            Model = model ?? _config.Model, Effort = effort, QualityTier = qualityTier, NodeId = _nodeId,
            Placement = SessionPlacementScope.Parse(SessionPlacementScope.Current), AccessLevel = SessionAccessLevels.Ask,
            NativeDeveloperInstructions = developerInstructions,
            SupportedAccessLevels = Levels, Unattended = access.Unattended, MaxAccessLevel = access.MaxAccessLevel,
            AccessLevelSource = access.Source, AccessLevelBeforePlan = access.AccessLevelBeforePlan, PermissionMode = "default",
        };
        await _lifecycle.WaitAsync();
        try
        {
            var googleOwner = GoogleOwner;
            var eligibleForGoogle = (googleOwner is null || googleOwner == userId)
                && CanUseGoogle(provenance, userId, access.Unattended, confidential, developerInstructions);
            if (_isLegacyPersonal && (!eligibleForGoogle || userId != LegacyOwner))
                return Refused(DirectRequired, "person_required");

            var googleProfile = eligibleForGoogle ? GetGoogleProfile(userId!) : null;
            var mode = SelectCredential(ConnectionMode, eligibleForGoogle, googleProfile is not null, HasKey());
            if (mode is null)
                return Refused(KeyRequired, "antigravity_auth_required");

            var saved = new SavedSession(info, mode, scratchDirectory, DeveloperInstructions: developerInstructions,
                PersonalProfile: mode == Personal ? googleProfile ?? PersonalProfileFor(userId!) : null);
            var runtime = await OpenAsync(saved);
            if (runtime is null) return null;
            try
            {
                var job = _jobs.CreateJob(new JobSubmission("ai-session", Id,
                    JsonSerializer.Serialize(new { sessionId = info.Id, projectPath, repositoryId }),
                    provenance, Name: info.ProjectName, Rationale: "Antigravity ACP session", Confidential: confidential));
                info.JobId = job.Id;
                if (!job.IsIdempotencyReuse) _jobs.StartInvocation(job.Id, provenance);
                Register(runtime);
                PluginEvent?.Invoke("session.created", info);
                return info;
            }
            catch
            {
                runtime.Connection.Dispose();
                if (info.JobId is { } job) _jobs.MarkFailed(job, "Could not persist the Antigravity session.");
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    public Task<UnifiedSessionInfo?> ResumeSessionAsync(string sessionId) => ResumeAsync(sessionId, null);
    public Task<UnifiedSessionInfo?> ResumeSessionAsync(string sessionId, JobProvenance provenance)
        => ResumeAsync(sessionId, provenance);

    private async Task<UnifiedSessionInfo?> ResumeAsync(string id, JobProvenance? provenance)
    {
        await _lifecycle.WaitAsync();
        try
        {
            var saved = _store.Get(id);
            if (saved is null) return Refused("Antigravity session not found.", "session_not_found");
            if (saved.AuthMode == Personal && (provenance is null || !AllowsPersonalInput(saved, provenance)))
                return Refused(DirectRequired, "person_required");
            if (_sessions.TryGetValue(id, out var running)) return running.Saved.Info;
            if (!SessionStopReasons.IsAutoResumable(saved.Info.StopReason))
                return Refused("This Antigravity session has ended.", "session_not_resumable");
            var runtime = await OpenAsync(saved);
            if (runtime is null) return null;
            try
            {
                runtime.Saved.Info.Status = SessionStatus.Idle;
                runtime.Saved.Info.StopReason = null;
                runtime.Saved.Info.StoppedAt = null;
                Register(runtime);
                runtime.Saved.Info.NativeDeveloperInstructions = runtime.Saved.DeveloperInstructions;
                if (provenance is not null && saved.Info.JobId is { } job)
                    _jobs.StartInvocation(job, provenance, JobEventKind.Resumed);
                Updated(runtime.Saved.Info);
                return runtime.Saved.Info;
            }
            catch
            {
                runtime.Connection.Dispose();
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<Session?> OpenAsync(SavedSession saved)
    {
        LastStartError = LastStartErrorCode = null;
        if (ResolveCli() is not { } cli)
        {
            Refused("Could not find the official Antigravity CLI (agy).", "cli_missing");
            return null;
        }
        var key = ProviderKeyBindings.Release(_config, GeminiEndpoint);
        var authMode = saved.AuthMode;
        if (authMode == ApiKey && string.IsNullOrWhiteSpace(key))
        {
            Refused(KeyRequired, "antigravity_auth_required");
            return null;
        }

        var nativeProfile = NativeProfile(saved);
        var env = BuildEnvironment(authMode, key);
        _host.Files.CreateDirectory(_host.Path(nativeProfile));
        var args = new List<string>
        {
            "acp", "--sandbox", "--disable-telemetry", "--include-default-customizations=false",
            "--gemini-dir", nativeProfile, "--app-data-dir", "cli",
        };
        if (saved.ScratchDirectory is { Length: > 0 } scratch)
            args.AddRange(["--add-dir", scratch]);
        AcpConnection? connection = null;
        try
        {
            var timeoutDuration = authMode == Personal && _store.GetGoogleOwner() is null
                ? TimeSpan.FromMinutes(2)
                : RequestTimeout;
            using var timeout = new CancellationTokenSource(timeoutDuration);
            var process = _host.Processes.Start(new HostSpawnSpec
            {
                FileName = cli, ArgumentList = args, WorkingDirectory = _host.Path(saved.Info.ProjectPath),
                ScratchDirectory = saved.ScratchDirectory,
                EnvironmentBase = EnvironmentBase.Empty, EnvironmentOverlay = env, OwnerLabel = Id,
                Containment = ContainmentMode.Session, CreateNoWindow = true,
                StandardInput = StdioMode.Pipe, StandardOutput = StdioMode.Pipe, StandardError = StdioMode.Pipe,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            }) ?? throw new IOException("Antigravity CLI did not start.");
            connection = new AcpConnection(process);
            connection.Start();
            var initialize = await connection.RequestAsync("initialize", new
            {
                protocolVersion = 1, clientInfo = new { name = "RedCompute", version = "1" },
                clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false },
            }, timeout.Token);
            if (initialize.Integer("protocolVersion") != 1)
                throw new IOException("Antigravity did not negotiate ACP v1.");
            var capabilities = initialize.Field("agentCapabilities");
            if (capabilities.Field("sessionCapabilities").Field("resume").ValueKind != JsonValueKind.Object)
                throw new IOException("This Antigravity build does not advertise native session resume.");
            if (!initialize.Items("authMethods").Any(method => method.Text("id") == authMode))
                throw new IOException("This Antigravity build does not advertise the requested sign-in mode.");
            await connection.RequestAsync("authenticate", new { methodId = authMode }, timeout.Token);
            if (authMode == Personal && saved.PersonalProfile is { } profile && profile != LegacyPersonalEntity)
                _store.BindGoogleOwner(saved.Info.UserId!);

            var info = saved.Info;
            var sessionArgs = new Dictionary<string, object>
            {
                ["cwd"] = info.ProjectPath,
                ["mcpServers"] = Array.Empty<object>(),
            };
            if (info.ProviderSessionId is { } providerSessionId) sessionArgs["sessionId"] = providerSessionId;
            if (!string.IsNullOrWhiteSpace(saved.DeveloperInstructions))
            {
                if (initialize.Field("agentCapabilities").Field("_meta").Field("antigravity")
                    .Field("systemPrompt").Field("append").ValueKind != JsonValueKind.True)
                    throw new IOException("This Antigravity build does not advertise native developer instructions.");
                sessionArgs["_meta"] = new { antigravity = new { systemPrompt = new { append = saved.DeveloperInstructions } } };
            }
            var opened = info.ProviderSessionId is null
                ? await connection.RequestAsync("session/new", sessionArgs, timeout.Token)
                : await connection.RequestAsync("session/resume", sessionArgs, timeout.Token);
            info.ProviderSessionId ??= opened.Text("sessionId") ?? throw new IOException("Antigravity did not return a session ID.");
            var runtime = new Session(saved with { ProcessId = process.Id, ProcessStarted = process.CreatedUtcTicks }, connection);
            runtime.Options = AcpOptions.From(opened);
            await SetNativeModeAsync(runtime, timeout.Token);
            if (!await SelectModelAsync(runtime, info.Model, info.Effort, timeout.Token))
                throw new IOException("The requested Antigravity model or thinking level is unavailable for this account.");
            connection.Notification = update => OnUpdate(runtime, update);
            connection.AgentRequest = (method, packet) => OnAgentRequestAsync(runtime, method, packet);
            connection.Disconnected = () => _ = Task.Run(() => OnDisconnectedAsync(runtime));
            return runtime;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            connection?.Dispose();
            _log($"[Antigravity] ACP start failed ({ex.GetType().Name}).", null);
            Refused(ex is AcpException { Code: -32000 } or OperationCanceledException
                    ? "Antigravity authentication or startup did not complete. Verify the sign-in or key on this host."
                    : ex is AcpException or IOException ? ex.Message : "Antigravity failed to start or rejected the requested session configuration.",
                "antigravity_start_failed");
            return null;
        }
    }

    private Dictionary<string, string> BuildEnvironment(string authMode, string? key)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Preserve OS and identity-store discovery. Suite tokens and unrelated provider credentials never enter the child.
        foreach (var name in new[] { "PATH", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "SYSTEMROOT", "WINDIR",
                     "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR",
                     "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "DISPLAY", "WAYLAND_DISPLAY" })
            if (_host.Platform.GetEnvironmentVariable(name) is { } value) env[name] = value;
        if (authMode == ApiKey)
        {
            env["GEMINI_API_KEY"] = key!;
            env["GOOGLE_GEMINI_BASE_URL"] = GeminiEndpoint.AbsoluteUri.TrimEnd('/');
        }
        if (authMode == Cloud)
            foreach (var name in new[] { "GOOGLE_CLOUD_PROJECT", "GOOGLE_CLOUD_LOCATION", "GOOGLE_APPLICATION_CREDENTIALS" })
                if (_host.Platform.GetEnvironmentVariable(name) is { } value) env[name] = value;
        return env;
    }

    private void Register(Session session)
    {
        _store.Save(session.Saved);
        _sessions[session.Saved.Info.Id] = session;
    }

    private UnifiedSessionInfo? Refused(string message, string code)
    {
        LastStartError = message;
        LastStartErrorCode = code;
        return null;
    }

    private void Updated(UnifiedSessionInfo info) => PluginEvent?.Invoke("session.updated", info);
    private void Emit(string id, UnifiedStreamEvent stream) => SessionStreamEvent?.Invoke(id, stream);
    private static bool IsRunning(SessionStatus status) => status is SessionStatus.Active or SessionStatus.Starting or SessionStatus.Idle;

    private sealed class Session(SavedSession saved, AcpConnection connection)
    {
        internal SavedSession Saved = saved;
        internal readonly AcpConnection Connection = connection;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly object StreamGate = new();
        internal readonly ConcurrentDictionary<string, Permission> Permissions = new();
        internal AntigravityTurn? Turn;
        internal AcpOptions Options = new();
    }
}
