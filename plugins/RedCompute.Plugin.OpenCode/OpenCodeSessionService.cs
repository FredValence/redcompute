using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.OpenCode;

public partial class OpenCodeSessionService
{
    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new();
    private readonly ConcurrentDictionary<string, IHostProcess> _runningProcesses = new();
    private readonly OpenCodeConfig _config;
    private readonly IJobTracker _jobTracker;
    private readonly IOpenCodeSessionStore _store;
    private readonly IOpenCodeNativeSessionReader _nativeSessionReader;
    private readonly IAcceleratorAdmissionCoordinator? _acceleratorAdmission;
    private readonly Action<string, Guid?> _log;
    private readonly IExecutionHost _host;
    private readonly Func<string, ProviderConfig?>? _resolveSharedProfile;
    private readonly ISessionScratchAllocator? _scratchAllocator;

    internal NpmCliVersionManager CliVersionManager { get; }

    /// <summary>Containment owner of the ACP session process tree.</summary>
    internal const string AcpOwner = "opencode";

    /// <summary>Containment owner of the non-interactive exec process tree.</summary>
    internal const string ExecOwner = "opencode-exec";

    /// <summary>
    /// Launch seams for the ACP session process and the non-interactive exec process, typed on the
    /// execution host's spec. Both default to the host's launch: locally
    /// <c>SessionProcessContainment.Start</c> under <see cref="AcpOwner"/> / <see cref="ExecOwner"/>, as before.
    /// </summary>
    internal Func<HostSpawnSpec, IHostProcess?> LaunchAcpProcess { get; set; }
    internal Func<HostSpawnSpec, IHostProcess?> LaunchExecProcess { get; set; }
    internal Func<HostSpawnSpec, Task<string[]>> ReadEnabledMcpServers { get; set; }

    public event Action<OpenCodeSessionInfo>? SessionCreated;
    public event Action<OpenCodeSessionInfo>? SessionUpdated;
    public event Action<string, string>? SessionEnded;
    public event Action<string, OpenCodeStreamEvent>? StreamEvent;

    public void EmitStreamEvent(string key, OpenCodeStreamEvent evt) => StreamEvent?.Invoke(key, evt);

    private string? _lastStartError;

    /// <summary>Setting the message clears <see cref="LastStartErrorCode"/>; set the code after the message.</summary>
    public string? LastStartError
    {
        get => _lastStartError;
        private set { _lastStartError = value; LastStartErrorCode = null; }
    }

    public string? LastStartErrorCode { get; private set; }

    internal class ManagedSession
    {
        public OpenCodeSessionInfo Info { get; }
        public IHostProcess Process { get; }
        public CancellationTokenSource Cts { get; }
        public List<OpenCodeStreamEvent> MessageHistory { get; } = new();
        // Provider-neutral uid shared by all events of the current assistant
        // turn; cleared when a user message starts the next turn.
        public string? CurrentAssistantUid { get; set; }
        public string? AcpSessionId { get; set; }
        public HashSet<string> KnownNativePartIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FinalizedProviderMessageIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string MessageId, string Type), StringBuilder> StreamedContent { get; } = new();
        public Dictionary<string, OpenCodeNativeMessageVisibility> MessageVisibility { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<OpenCodeAttachment>> PendingToolAttachments { get; } = new(StringComparer.Ordinal);
        public bool HasCompletedTerminalMessage { get; set; }
        public bool PendingCheckpoint { get; set; }
        public List<(string Type, string Content, string MessageId)> DeferredLiveChunks { get; } = new();
        public object TurnStateLock { get; } = new();
        public SemaphoreSlim AdmissionLock { get; } = new(1, 1);
        public bool IsLoadingHistory { get; set; }
        public bool InferenceStateUnknown { get; set; }
        public IReadOnlySet<string>? InferenceModelScope { get; init; }
        public ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> PendingRequests { get; } = new();
        // session/request_permission calls parked as permission cards, keyed by request id.
        public ConcurrentDictionary<string, PendingPermission> PendingPermissions { get; } = new();
        private int _nextRequestId;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public ManagedSession(OpenCodeSessionInfo info, IHostProcess process, CancellationTokenSource cts)
        {
            Info = info;
            Process = process;
            Cts = cts;
        }

        public int GetNextRequestId() => Interlocked.Increment(ref _nextRequestId);
        public SemaphoreSlim WriteLock => _writeLock;
    }

    public OpenCodeSessionService(OpenCodeConfig config, IJobTracker jobTracker, IOpenCodeSessionStore store,
        Action<string, Guid?> log, IAcceleratorAdmissionCoordinator? acceleratorAdmission = null,
        IExecutionHost? host = null, Func<string, ProviderConfig?>? resolveSharedProfile = null,
        ISessionScratchAllocator? scratchAllocator = null)
        : this(config, jobTracker, store, log,
            new OpenCodeNativeSessionReader(
                OpenCodeNativeSessionReader.ResolveDbPath(host ?? LocalExecutionHost.Shared, config.OpenCodeDataHome),
                host ?? LocalExecutionHost.Shared),
            acceleratorAdmission, host, resolveSharedProfile, scratchAllocator)
    {
    }

    /// <param name="host">
    /// The machine OpenCode runs on: its CLI, project directories, instruction files, file requests
    /// and opencode.db. Null is node zero's local host.
    /// </param>
    internal OpenCodeSessionService(OpenCodeConfig config, IJobTracker jobTracker, IOpenCodeSessionStore store,
        Action<string, Guid?> log, IOpenCodeNativeSessionReader nativeSessionReader,
        IAcceleratorAdmissionCoordinator? acceleratorAdmission = null, IExecutionHost? host = null,
        Func<string, ProviderConfig?>? resolveSharedProfile = null, ISessionScratchAllocator? scratchAllocator = null)
    {
        // The host first: recovery below already kills recorded PIDs on it.
        _host = host ?? LocalExecutionHost.Shared;
        LaunchAcpProcess = spec => _host.Processes.Start(spec);
        LaunchExecProcess = spec => _host.Processes.Start(spec);
        ReadEnabledMcpServers = ResolveEnabledMcpServersAsync;
        _config = config;
        _resolveSharedProfile = resolveSharedProfile;
        _scratchAllocator = scratchAllocator;
        CliVersionManager = new NpmCliVersionManager(
            "opencode-ai", "OpenCode", ResolveOpenCodePath, GetCliSessionState,
            static (_, _) => Task.CompletedTask, host: _host);
        _jobTracker = jobTracker;
        _store = store;
        _nativeSessionReader = nativeSessionReader;
        _acceleratorAdmission = acceleratorAdmission;
        _log = log;
        RecoverSessions();
    }

    private void RecoverSessions()
    {
        try
        {
            var active = _store.GetActiveSessions();
            foreach (var s in active)
            {
                TryKillByPid(s.ProcessId);
                s.Status = "Stopped";
                s.StopReason = PlannedRestartCheckpoint.ContainsSession("opencode", s.Id)
                    ? "maintenance_restart"
                    : "orphaned_on_restart";
                s.StoppedAt = DateTimeOffset.UtcNow;
                s.ProcessId = null;
                _log($"[OpenCode] Killed orphaned session {s.Id} ({s.ProjectName}, PID {s.ProcessId})", null);
                _store.SaveSession(s);
            }
        }
        catch (Exception ex)
        {
            _log($"[OpenCode] Failed to recover sessions: {ex.Message}", null);
        }

    }

    // ===== ACP Interactive Session Methods =====

    public async Task<OpenCodeSessionInfo?> StartSession(string projectPath, string? model,
        string? userId, string? userName, string? userAvatarUrl, string? endpointUrl,
        string? apiKey, string? effort, int? thinkingBudget, string? qualityTier,
        string? providerEntity, Guid? repositoryId, JobProvenance provenance,
        string? scratchDirectory = null, bool confidential = false,
        string? developerInstructions = null)
    {
        var access = SessionAccessScope.Current;
        var placement = SessionPlacementScope.Current;
        if (_sessions.Count >= _config.MaxSessions)
        {
            LastStartError = $"Max sessions reached ({_config.MaxSessions})";
            return null;
        }
        if (!ProjectPathExists(projectPath))
        {
            LastStartError = $"Project path not found: {projectPath}";
            LastStartErrorCode = SessionStopReasons.ProjectPathMissing;
            return null;
        }

        var handoff = SessionHandoffScope.Current;
        var id = handoff?.RuntimeSessionId ?? Guid.NewGuid().ToString("N")[..12];
        developerInstructions = handoff?.WithInstructions(developerInstructions) ?? developerInstructions;
        var info = new OpenCodeSessionInfo
        {
            Id = id,
            ProjectName = Path.GetFileName(projectPath),
            ProjectPath = projectPath,
            Placement = placement,
            ScratchDirectory = scratchDirectory,
            RepositoryId = repositoryId,
            Status = "Starting",
            StopReason = null,
            StoppedAt = null,
            StartedAt = DateTimeOffset.UtcNow,
            UserId = userId,
            UserName = userName,
            UserAvatarUrl = userAvatarUrl,
            QualityTier = qualityTier,
            Effort = effort,
            ProviderEntity = providerEntity,
            DeveloperInstructions = developerInstructions,
            // Not started through RedCompute's access rules: ask, the fail-closed level.
            Access = access is { AccessLevel: not null } ? access : new SessionAccessState(SessionAccessLevels.Ask),
        };

        var (session, error) = await SpawnAcpSession(info, projectPath, null, model, effort,
            thinkingBudget, scratchDirectory, developerInstructions);
        if (session == null)
        {
            LastStartError = error;
            return null;
        }

        info.Status = "Idle";
        info.ProcessId = session.Process.Id;

        var inputJson = JsonSerializer.Serialize(new
        {
            projectPath,
            repositoryId = info.RepositoryId,
            projectName = info.ProjectName,
            sessionId = id,
        });
        var job = _jobTracker.CreateJob(new JobSubmission("ai-session", "OpenCode", inputJson,
            provenance, Name: info.ProjectName, Rationale: "Interactive session",
            Confidential: confidential));
        if (!job.IsIdempotencyReuse) _jobTracker.StartInvocation(job.Id, provenance);
        info.JobId = job.Id;

        PersistSessionRecord(info);
        _log($"[OpenCode] Session {id} started for {info.ProjectName} (PID {session.Process.Id}, ACP session {session.AcpSessionId}, Job {job.Id})", null);
        SessionCreated?.Invoke(info);

        return info;
    }

    public async Task<OpenCodeSessionInfo?> ResumeSession(string sessionId, JobProvenance? provenance = null)
    {
        if (_sessions.TryGetValue(sessionId, out var running))
        {
            LastStartError = null;
            return running.Info;
        }
        if (_sessions.Count >= _config.MaxSessions)
        {
            LastStartError = $"Max sessions reached ({_config.MaxSessions})";
            return null;
        }

        var record = _store.FindSession(sessionId);
        if (record == null)
        {
            LastStartError = "Session not found";
            return null;
        }
        if (string.IsNullOrEmpty(record.OpenCodeSessionId))
        {
            LastStartError = "Session has no OpenCode session ID to resume";
            return null;
        }
        if (!ProjectPathExists(record.ProjectPath))
        {
            LastStartError = $"Project path not found: {record.ProjectPath}";
            LastStartErrorCode = SessionStopReasons.ProjectPathMissing;
            // Park under a non-auto-resumable reason so recovery paths do not retry in a loop.
            record.StopReason = SessionStopReasons.ProjectPathMissing;
            record.StoppedAt ??= DateTimeOffset.UtcNow;
            _store.SaveSession(record);
            return null;
        }

        record.Dismissed = false;
        _store.SaveSession(record);

        var info = new OpenCodeSessionInfo
        {
            Id = record.Id,
            ProjectName = record.ProjectName,
            ProjectPath = record.ProjectPath,
            NodeId = record.NodeId,
            Placement = record.Placement,
            ScratchDirectory = record.ScratchDirectory,
            RepositoryId = record.RepositoryId,
            Status = "Starting",
            StopReason = null,
            StartedAt = record.StartedAt,
            Model = record.Model,
            OpenCodeSessionId = record.OpenCodeSessionId,
            Title = record.Title,
            MessageCount = record.MessageCount,
            CostUsd = record.CostUsd,
            InputTokens = record.InputTokens,
            PromptCache = record.PromptCache,
            OutputTokens = record.OutputTokens,
            ContextWindow = record.ContextWindow,
            Effort = record.Effort,
            InferenceModels = ReadInferenceModels(record.InferenceModelsJson),
            InferenceSettingsPinned = record.InferenceSettingsPinned,
            QualityTier = record.QualityTier,
            ProviderEntity = record.ProviderEntity,
            Source = record.Source,
            UserId = record.UserId,
            UserName = record.UserName,
            UserAvatarUrl = record.UserAvatarUrl,
            DeveloperInstructions = SessionHandoffScope.For(record.Id)?.WithInstructions(record.DeveloperInstructions)
                ?? record.DeveloperInstructions,
            AccessLevel = record.AccessLevel,
            MaxAccessLevel = record.MaxAccessLevel,
            AccessLevelBeforePlan = record.AccessLevelBeforePlan,
            Unattended = record.Unattended,
            AccessLevelSource = record.AccessLevelSource,
        };

        var (session, error) = await SpawnAcpSession(
            info, record.ProjectPath, record.OpenCodeSessionId,
            scratchDirectory: record.ScratchDirectory,
            developerInstructions: info.DeveloperInstructions);
        if (session == null)
        {
            LastStartError = error;
            return null;
        }

        info.Status = "Idle";
        info.ProcessId = session.Process.Id;

        provenance ??= record.JobId is { } existingJobId
            ? _jobTracker.GetJob(existingJobId)?.CreationProvenance
            : null;
        if (provenance is null)
        {
            LastStartError = "A tracked job with provenance is required to resume this session";
            if (_sessions.TryRemove(sessionId, out var orphan))
                try { orphan.Process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        if (record.JobId.HasValue)
        {
            info.JobId = record.JobId.Value;
            _jobTracker.StartInvocation(record.JobId.Value, provenance, JobEventKind.Resumed);
        }
        else
        {
            var job = _jobTracker.CreateJob(new JobSubmission("ai-session", "OpenCode",
                JsonSerializer.Serialize(new { projectPath = record.ProjectPath, projectName = record.ProjectName, resumed = true }),
                provenance, Name: record.ProjectName, Rationale: "Resumed session"));
            _jobTracker.StartInvocation(job.Id, provenance, JobEventKind.Resumed);
            info.JobId = job.Id;
        }

        PersistSessionRecord(info);
        _log($"[OpenCode] Session {sessionId} resumed for {info.ProjectName} (PID {session.Process.Id}, ACP session {session.AcpSessionId}, Job {info.JobId})", null);
        SessionUpdated?.Invoke(info);

        return info;
    }

    private async Task<(ManagedSession? session, string? error)> SpawnAcpSession(
        OpenCodeSessionInfo info, string projectPath, string? existingSessionId,
        string? model = null, string? effort = null, int? thinkingBudget = null,
        string? scratchDirectory = null, string? developerInstructions = null)
    {
        // Start and resume both come through here. Before the launch gate.
        var scratch = await SessionScratch.ForSessionAsync(_scratchAllocator, _host, info.Id, scratchDirectory, _log);
        info.ScratchDirectory = scratch.Persisted;
        return await CliVersionManager.RunWhenInstallIdleAsync(spawned => SpawnAcpSessionCore(
            info, projectPath, existingSessionId, model, effort, thinkingBudget,
            scratch.Launch, developerInstructions, spawned));
    }

    private async Task<(ManagedSession? session, string? error)> SpawnAcpSessionCore(
        OpenCodeSessionInfo info, string projectPath, string? existingSessionId,
        string? model, string? effort, int? thinkingBudget,
        string? scratchDirectory, string? developerInstructions, Action spawned)
    {
        var opencodePath = ResolveOpenCodePath();
        if (opencodePath == null)
            return (null, "Could not find 'opencode' CLI. Install opencode or set OpenCodePath in config.");

        // The variables set over the inherited environment, in the order they were always set.
        var environment = NewEnvironment(_host);
        var profile = info.ProviderEntity is { } reference ? _resolveSharedProfile?.Invoke(reference) : null;
        if (info.InferenceSettingsPinned && info.ProviderEntity is not null && profile is null)
            return (null, "The OpenCode Provider for the saved inference settings is unavailable.");
        var resolvedModel = model ?? _config.Model;
        if (profile is not null)
        {
            effort ??= info.Effort;
            var applied = OpenCodeProviderProfile.Apply(_host, environment, profile, model ?? info.Model,
                info.InferenceSettingsPinned ? null : effort);
            if (applied.Error is not null) return (null, applied.Error);
            resolvedModel = applied.Model;
        }

        if (SessionScratch.Environment(scratchDirectory, sessionId: info.Id) is { } scratchEnvironment)
            foreach (var (key, value) in scratchEnvironment)
                environment[key] = value;
        ApplyDeveloperInstructions(_host, environment, info.Id, WithAccessNote(info, developerInstructions));
        environment[PermissionEnvironment] = SessionPermissionOverride;
        ApplyConfiguredDataHome(_host, environment, _config.OpenCodeDataHome);
        var spec = new HostSpawnSpec
        {
            FileName = opencodePath,
            ArgumentList = ["acp"],
            WorkingDirectory = _host.Path(projectPath),
            EnvironmentOverlay = environment,
            StandardInput = StdioMode.Pipe,
            StandardOutput = StdioMode.Pipe,
            StandardError = StdioMode.Pipe,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            UseShellExecute = false,
            Containment = ContainmentMode.Session,
            OwnerLabel = AcpOwner,
        };

        IHostProcess process;
        try
        {
            await SuppressInheritedMcpAsync(spec, environment);
            var launched = LaunchAcpProcess(spec);
            if (launched == null)
                return (null, "Failed to start opencode acp.");
            process = launched;
            spawned();
        }
        catch (Exception ex)
        {
            return (null, $"Failed to start opencode acp: {ex.Message}");
        }

        process.StandardInput.NewLine = "\n";

        var cts = new CancellationTokenSource();
        var session = new ManagedSession(info, process, cts)
        {
            InferenceModelScope = info.ProviderEntity is null ? null : DeclaredInferenceModels(profile),
        };

        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => OnProcessExited(info.Id);

        // Context-free: the readers never run on the caller's SynchronizationContext, whoever
        // launched the session (an HTTP request, the input queue, recovery at boot).
        _ = DetachedWork.Start(() => ReadStdout(session));
        _ = DetachedWork.Start(() => ReadStderr(session));

        try
        {
            var initializeResult = await SendRequest(session, "initialize", new
            {
                protocolVersion = 1,
                clientCapabilities = new
                {
                    fs = new { readTextFile = true, writeTextFile = true },
                },
                clientInfo = new { name = "RedCompute", title = "RedCompute", version = "1.0.0" },
            }, timeoutSeconds: 60);

            JsonElement sessionResult;
            SessionInferenceOptions? initialOptions = null;
            var sessionMcpServers = BuildSessionMcpServers(environment);
            if (existingSessionId != null)
            {
                SeedKnownNativeParts(session, existingSessionId);
                var resumeSupported = initializeResult.TryGetProperty("agentCapabilities", out var capabilities)
                    && capabilities.TryGetProperty("sessionCapabilities", out var sessionCapabilities)
                    && sessionCapabilities.TryGetProperty("resume", out _);

                if (resumeSupported)
                {
                    sessionResult = await SendRequest(session, "session/resume", new
                    {
                        sessionId = existingSessionId,
                        cwd = projectPath,
                        mcpServers = sessionMcpServers,
                    }, timeoutSeconds: 60);
                }
                else
                {
                    session.IsLoadingHistory = true;
                    try
                    {
                        sessionResult = await SendRequest(session, "session/load", new
                        {
                            sessionId = existingSessionId,
                            cwd = projectPath,
                            mcpServers = sessionMcpServers,
                        }, timeoutSeconds: 60);
                    }
                    finally
                    {
                        session.IsLoadingHistory = false;
                    }
                }
                session.AcpSessionId = existingSessionId;
                RefreshPromptCache(session);
            }
            else
            {
                sessionResult = await SendRequest(session, "session/new", new
                {
                    cwd = projectPath,
                    mcpServers = sessionMcpServers,
                }, timeoutSeconds: 60);

                if (sessionResult.TryGetProperty("sessionId", out var sid))
                {
                    session.AcpSessionId = sid.GetString();
                    info.OpenCodeSessionId = session.AcpSessionId;
                }

                if (!string.IsNullOrEmpty(resolvedModel) && session.AcpSessionId != null)
                {
                    initialOptions = ParseInferenceOptions(await SetConfigAsync(session, "model", resolvedModel));
                }

                if (profile is null && !string.IsNullOrEmpty(effort) && session.AcpSessionId != null)
                {
                    try
                    {
                        initialOptions = ParseInferenceOptions(await SetConfigAsync(session, "effort", effort)) ?? initialOptions;
                    }
                    catch (Exception ex) { _log($"[OpenCode] Failed to set effort for {info.Id}: {ex.Message}", null); }
                }

                if (thinkingBudget != null && session.AcpSessionId != null)
                {
                    try
                    {
                        await SendRequest(session, "session/set_config_option", new
                        {
                            sessionId = session.AcpSessionId,
                            configId = "thinking_budget",
                            value = thinkingBudget.Value,
                        });
                    }
                    catch (Exception ex) { _log($"[OpenCode] Failed to set thinking_budget for {info.Id}: {ex.Message}", null); }
                }
            }

            if (existingSessionId is not null && info.InferenceSettingsPinned && info.Model is { } recordedModel)
            {
                session.InferenceStateUnknown = true;
                var confirmed = await SelectInferenceOptionsAsync(session, recordedModel, info.Effort);
                if (confirmed is null || confirmed.Effort != info.Effort)
                    throw new InvalidOperationException("OpenCode could not restore the saved inference settings.");
                AcceptInferenceOptions(info, confirmed);
                session.InferenceStateUnknown = false;
            }
            else
            {
                if (profile is not null && !string.IsNullOrWhiteSpace(effort) && session.AcpSessionId is not null)
                    initialOptions = ParseInferenceOptions(await SetConfigAsync(session, "effort", effort)) ?? initialOptions;
                if ((initialOptions ?? ParseInferenceOptions(sessionResult)) is { } options)
                    AcceptInferenceOptions(info, options);
                else
                {
                    if (sessionResult.TryGetProperty("_meta", out var meta)
                        && meta.TryGetProperty("opencode", out var oc)
                        && oc.TryGetProperty("modelId", out var modelId))
                        info.Model = modelId.GetString();
                    if (!string.IsNullOrEmpty(resolvedModel) && (existingSessionId == null || profile is not null))
                        info.Model = resolvedModel;
                }
            }

            _sessions[info.Id] = session;
            return (session, null);
        }
        catch (Exception ex)
        {
            _log($"[OpenCode] ACP initialization failed for {info.Id}: {ex.Message}", null);
            CleanupSessionResources(session);
            return (null, $"ACP initialization failed: {ex.Message}");
        }
    }

    public async Task<bool> SendInput(string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson = null, string? messageUid = null, string? displayContent = null)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return false;

        await session.AdmissionLock.WaitAsync(session.Cts.Token);
        IAsyncDisposable? acceleratorLease = null;
        try
        {
            if (session.Info.Status != "Idle" || !await RestoreInferenceBeforeInputAsync(session)) return false;

            try
            {
                acceleratorLease = await AcquireForModelAsync(session.Info.Model, session.Cts.Token);
                // Finish a failed preceding checkpoint under its original turn
                // identity before admitting another user turn.
                if (session.PendingCheckpoint) ReconcileAvailableParts(session);
                var content = SessionInputFormatting.UserText(input);
                var promptBlocks = BuildPromptBlocks(input);
                var acceptedMessageUid = messageUid ?? Guid.NewGuid().ToString("N");

                lock (session.TurnStateLock)
                {
                    session.CurrentAssistantUid = Guid.NewGuid().ToString("N");
                    session.StreamedContent.Clear();
                    session.MessageVisibility.Clear();
                    session.PendingToolAttachments.Clear();
                    session.HasCompletedTerminalMessage = false;
                    session.DeferredLiveChunks.Clear();
                }

                var transcriptContent = SessionInputFormatting.TranscriptText(input, displayContent);
                _store.AddMessage(new OpenCodeMessageRecord
                {
                    SessionId = sessionId,
                    Role = "user",
                    EventType = "text",
                    Content = transcriptContent,
                    MessageUid = acceptedMessageUid,
                    ProviderPartId = $"accepted-user:{acceptedMessageUid}",
                    Timestamp = DateTimeOffset.UtcNow,
                    AttachmentsJson = attachmentsJson,
                });

                session.Info.MessageCount++;
                session.Info.Status = "Active";
                PersistSessionRecord(session.Info);
                SessionUpdated?.Invoke(session.Info);

                var requestId = session.GetNextRequestId();
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                session.PendingRequests[requestId] = tcs;

                await WriteJsonLine(session, new
                {
                    jsonrpc = "2.0",
                    id = requestId,
                    method = "session/prompt",
                    @params = new { sessionId = session.AcpSessionId, prompt = promptBlocks },
                });

                _ = HandlePromptResponse(session, tcs.Task, acceleratorLease);
                acceleratorLease = null;

                return true;
            }
            catch (Exception ex)
            {
                _log($"[OpenCode] Failed to send message to {sessionId}: {ex.Message}", null);
                session.Info.Status = "Idle";
                PersistSessionRecord(session.Info);
                SessionUpdated?.Invoke(session.Info);
                return false;
            }
        }
        finally
        {
            if (acceleratorLease is not null)
                await acceleratorLease.DisposeAsync();
            session.AdmissionLock.Release();
        }
    }

    internal static List<object> BuildPromptBlocks(IReadOnlyList<SessionInputPart> input)
    {
        var promptBlocks = new List<object>();
        foreach (var part in input)
        {
            if (part.Type == "text" && !string.IsNullOrWhiteSpace(part.Text))
                promptBlocks.Add(new { type = "text", text = part.Text });
            else if (part.LegacyImage is { } legacy)
                promptBlocks.Add(new { type = "image", data = legacy.Base64, mimeType = legacy.MediaType });
            else if (part.Attachment is { Kind: "image" } image)
                promptBlocks.Add(new { type = "image", data = Convert.ToBase64String(StagedAttachments.ReadAllBytes(image)), mimeType = image.MediaType });
            else if (part.Attachment is { } file)
                // OpenCode 1.17.15's installed ACP surface does not expose a verified
                // resource/file prompt block, so use the portable generated path reference.
                promptBlocks.Add(new { type = "text", text = SessionInputFormatting.FileReference(file) });
        }
        return promptBlocks;
    }

    public Task<bool> SendMessage(string sessionId, string content, ImageAttachment[]? images = null, string? attachmentsJson = null, string? messageUid = null)
    {
        var input = new List<SessionInputPart>();
        if (!string.IsNullOrWhiteSpace(content)) input.Add(SessionInputPart.TextPart(content));
        if (images is not null) input.AddRange(images.Select(SessionInputPart.LegacyImagePart));
        return SendInput(sessionId, input, attachmentsJson, messageUid);
    }

    private async Task HandlePromptResponse(ManagedSession session, Task<JsonElement> responseTask,
        IAsyncDisposable? acceleratorLease)
    {
        try
        {
            var result = await responseTask.WaitAsync(session.Cts.Token);

            // Token counts come from usage_update notifications (cumulative),
            // so we don't accumulate from the prompt response to avoid double-counting.

            var stopReason = result.TryGetProperty("stopReason", out var sr) ? sr.GetString() : null;
            if (stopReason == "cancelled")
            {
                ReconcileAvailableParts(session);
                StreamEvent?.Invoke(session.Info.Id, new OpenCodeStreamEvent { Type = "status", Content = "interrupted" });
            }
            else
                await ReconcileCompletedTurn(session);
            RefreshPromptCache(session);
            session.Info.Status = "Idle";
            TryFetchOpenCodeTitle(session);
            PersistSessionRecord(session.Info);
            SessionUpdated?.Invoke(session.Info);

            if (string.IsNullOrEmpty(session.Info.Title))
                _ = RetryFetchTitle(session);
        }
        catch (OperationCanceledException)
        {
            // Session stopped/cancelled — lifecycle handled by StopSession/ForceKill
        }
        catch (Exception ex)
        {
            _log($"[OpenCode] Prompt response error for {session.Info.Id}: {ex.Message}", null);
            if (_sessions.ContainsKey(session.Info.Id))
            {
                session.Info.Status = "Idle";
                StreamEvent?.Invoke(session.Info.Id, new OpenCodeStreamEvent { Type = "error", Content = ex.Message });
                PersistSessionRecord(session.Info);
                SessionUpdated?.Invoke(session.Info);
            }
        }
        finally
        {
            if (acceleratorLease is not null)
                await acceleratorLease.DisposeAsync();
        }
    }

    private void TryFetchOpenCodeTitle(ManagedSession session)
    {
        if (!string.IsNullOrEmpty(session.Info.Title)) return;
        var acpSessionId = session.AcpSessionId;
        if (string.IsNullOrEmpty(acpSessionId)) return;

        try
        {
            var dbPath = OpenCodeNativeSessionReader.ResolveDbPath(_host, _config.OpenCodeDataHome);
            if (!_host.Files.FileExists(_host.Path(dbPath))) return;

            // Pooled, read-only, no busy timeout: the connection this lookup always opened.
            var rows = _host.Queries.QuerySqliteReadOnly(_host.Path(dbPath), "SELECT title FROM session WHERE id = @id",
                new Dictionary<string, object?> { ["@id"] = acpSessionId }, SqliteReadOptions.Default);
            var title = rows.Count > 0 ? rows[0]["title"] as string : null;
            if (!string.IsNullOrEmpty(title) && !title.StartsWith("New session - "))
            {
                session.Info.Title = title;
                if (session.Info.JobId.HasValue)
                    _jobTracker.UpdateName(session.Info.JobId.Value, title);
            }
        }
        catch (Exception ex) { _log($"[OpenCode] Failed to fetch title for {session.Info.Id}: {ex.Message}", null); }
    }

    private async Task RetryFetchTitle(ManagedSession session)
    {
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(3000);
            TryFetchOpenCodeTitle(session);
            if (!string.IsNullOrEmpty(session.Info.Title))
            {
                PersistSessionRecord(session.Info);
                SessionUpdated?.Invoke(session.Info);
                return;
            }
        }
    }

    public bool SendAnswer(string sessionId, string answer) => false;

    public InterruptResult InterruptSession(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return InterruptResult.NotFound;

        if (session.Info.Status != "Active")
            return InterruptResult.NotActive;

        try
        {
            SendNotification(session, "session/cancel", new { sessionId = session.AcpSessionId })
                .GetAwaiter().GetResult();
            CancelPendingPermissions(session, "cancelled", respond: true);
            return InterruptResult.Interrupted;
        }
        catch
        {
            return InterruptResult.Error;
        }
    }

    public async Task StopSession(string sessionId, string? reason = null)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            try
            {
                if (session.Info.Status == "Active")
                    await SendNotification(session, "session/cancel", new { sessionId = session.AcpSessionId });

                if (session.AcpSessionId != null)
                {
                    try { await SendRequest(session, "session/close", new { sessionId = session.AcpSessionId }, timeoutSeconds: 5); }
                    catch (Exception ex) { _log($"[OpenCode] session/close failed for {sessionId}: {ex.Message}", null); }
                }
            }
            catch (Exception ex) { _log($"[OpenCode] Error during graceful stop of {sessionId}: {ex.Message}", null); }

            CancelPendingPermissions(session, "session_ended", respond: false);
            session.Info.Status = "Stopped";
            session.Info.StopReason = reason ?? "user_stopped";
            session.Info.StoppedAt = DateTimeOffset.UtcNow;
            session.Info.ProcessId = null;

            foreach (var (_, tcs) in session.PendingRequests)
                tcs.TrySetCanceled();
            session.PendingRequests.Clear();

            CleanupSessionResources(session);

            CompleteSessionJob(session);
            PersistSessionRecord(session.Info);

            _log($"[OpenCode] Session {sessionId} stopped", null);
            SessionEnded?.Invoke(sessionId, "stopped");
            return;
        }

        var record = _store.FindSession(sessionId);
        if (record == null) return;
        var requestedReason = reason ?? SessionStopReasons.UserStopped;
        var explicitStopOfParked = requestedReason == SessionStopReasons.UserStopped
            && SessionStopReasons.IsAutoResumable(record.StopReason);
        if ((record.Status is "Stopped" or "Error") && !explicitStopOfParked) return;

        _log($"[OpenCode] Stopping unloaded session {sessionId} (PID {record.ProcessId})", null);

        TryKillByPid(record.ProcessId);

        record.Status = "Stopped";
        record.StopReason = requestedReason;
        record.StoppedAt = DateTimeOffset.UtcNow;
        record.ProcessId = null;
        _store.SaveSession(record);

        if (record.JobId.HasValue)
            _jobTracker.MarkCompleted(record.JobId.Value, resultJson: $"{{\"messages\":{record.MessageCount}}}", costUsd: record.CostUsd);

        SessionEnded?.Invoke(sessionId, "stopped");
    }

    public void ForceKill(string sessionId, string? reason = null)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            CancelPendingPermissions(session, "session_ended", respond: false);
            session.Info.Status = "Stopped";
            session.Info.StopReason = reason ?? "user_stopped";
            session.Info.StoppedAt = DateTimeOffset.UtcNow;
            session.Info.ProcessId = null;

            foreach (var (_, tcs) in session.PendingRequests)
                tcs.TrySetCanceled();
            session.PendingRequests.Clear();

            CleanupSessionResources(session);

            if (!SessionStopReasons.IsAutoResumable(reason))
                CompleteSessionJob(session);
            PersistSessionRecord(session.Info);

            SessionEnded?.Invoke(sessionId, "force_killed");
            return;
        }

        CancelExecution(sessionId);

        var record = _store.FindSession(sessionId);
        if (record == null) return;
        var requestedReason = reason ?? SessionStopReasons.UserStopped;
        var explicitStopOfParked = requestedReason == SessionStopReasons.UserStopped
            && SessionStopReasons.IsAutoResumable(record.StopReason);
        if ((record.Status is "Stopped" or "Error")
            && !SessionStopReasons.IsAutoResumable(requestedReason)
            && !explicitStopOfParked) return;

        TryKillByPid(record.ProcessId);

        record.Status = "Stopped";
        record.StopReason = requestedReason;
        record.StoppedAt = DateTimeOffset.UtcNow;
        record.ProcessId = null;
        _store.SaveSession(record);

        if (!SessionStopReasons.IsAutoResumable(requestedReason) && record.JobId.HasValue)
            _jobTracker.MarkCompleted(record.JobId.Value, resultJson: $"{{\"messages\":{record.MessageCount}}}", costUsd: record.CostUsd);

        SessionEnded?.Invoke(sessionId, "force_killed");
    }

    public IReadOnlyList<OpenCodeSessionInfo> GetResidentIdleSessions()
        => _sessions.Values
            .Where(session => session.Info.Status == "Idle")
            .Select(session => session.Info)
            .ToArray();

    public Task<bool> TryParkIdleSessionAsync(
        string sessionId, string stopReason, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(sessionId, out var session) || session.Info.Status != "Idle")
            return Task.FromResult(false);
        if (!_sessions.TryRemove(sessionId, out var removed) || !ReferenceEquals(session, removed))
            return Task.FromResult(false);
        if (session.Info.Status != "Idle")
        {
            _sessions.TryAdd(sessionId, session);
            return Task.FromResult(false);
        }

        foreach (var (_, request) in session.PendingRequests)
            request.TrySetCanceled();
        session.PendingRequests.Clear();
        CleanupSessionResources(session);
        session.Info.Status = "Stopped";
        session.Info.StopReason = stopReason;
        session.Info.StoppedAt = DateTimeOffset.UtcNow;
        session.Info.ProcessId = null;
        PersistSessionRecord(session.Info);
        SessionUpdated?.Invoke(session.Info);
        return Task.FromResult(true);
    }

    // ===== JSON-RPC over NDJSON =====

    private async Task<JsonElement> SendRequest(ManagedSession session, string method, object? @params = null, int timeoutSeconds = 30)
    {
        var requestId = session.GetNextRequestId();
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PendingRequests[requestId] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(session.Cts.Token);
        try
        {
            await WriteJsonLine(session, new { jsonrpc = "2.0", id = requestId, method, @params });
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!session.Cts.Token.IsCancellationRequested)
        {
            session.PendingRequests.TryRemove(requestId, out _);
            throw new TimeoutException($"ACP request '{method}' timed out after {timeoutSeconds}s");
        }
        catch
        {
            session.PendingRequests.TryRemove(requestId, out _);
            throw;
        }
    }

    private async Task SendNotification(ManagedSession session, string method, object? @params = null)
    {
        await WriteJsonLine(session, new { jsonrpc = "2.0", method, @params });
    }

    private async Task WriteJsonLine(ManagedSession session, object message)
    {
        var json = JsonSerializer.Serialize(message);
        await WriteRawJsonLine(session, json);
    }

    private async Task WriteRawJsonLine(ManagedSession session, string json)
    {
        await session.WriteLock.WaitAsync(session.Cts.Token);
        try
        {
            await session.Process.StandardInput.WriteLineAsync(json);
            await session.Process.StandardInput.FlushAsync();
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

    private async Task RespondToRequest(ManagedSession session, JsonElement requestRoot, object result)
    {
        var idJson = requestRoot.GetProperty("id").GetRawText();
        var resultJson = JsonSerializer.Serialize(result);
        await WriteRawJsonLine(session, $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"result\":{resultJson}}}");
    }

    private async Task RespondToRequestError(ManagedSession session, JsonElement requestRoot, string message)
    {
        var idJson = requestRoot.GetProperty("id").GetRawText();
        var errorJson = JsonSerializer.Serialize(new { code = -32000, message });
        await WriteRawJsonLine(session, $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"error\":{errorJson}}}");
    }

    // ===== Background Read Tasks =====

    private async Task ReadStdout(ManagedSession session)
    {
        var reader = session.Process.StandardOutput;
        try
        {
            while (await reader.ReadLineAsync(session.Cts.Token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    var hasId = root.TryGetProperty("id", out var idProp);
                    var hasMethod = root.TryGetProperty("method", out var methodProp);
                    var hasResult = root.TryGetProperty("result", out _);
                    var hasError = root.TryGetProperty("error", out var errorProp);

                    if (hasId && (hasResult || hasError) && !hasMethod)
                    {
                        var requestId = idProp.GetInt32();
                        if (session.PendingRequests.TryRemove(requestId, out var tcs))
                        {
                            if (hasResult)
                                tcs.TrySetResult(root.GetProperty("result").Clone());
                            else
                                tcs.TrySetException(new Exception($"ACP error: {errorProp}"));
                        }
                    }
                    else if (hasId && hasMethod)
                    {
                        _ = HandleAgentRequest(session, methodProp.GetString()!, root.Clone());
                    }
                    else if (hasMethod && !hasId)
                    {
                        var method = methodProp.GetString();
                        if (method == "session/update" && root.TryGetProperty("params", out var notifParams))
                            HandleSessionUpdate(session, notifParams);
                    }
                }
                catch (JsonException)
                {
                    _log($"[OpenCode] Non-JSON stdout: {(line.Length > 200 ? line[..200] + "..." : line)}", null);
                }
                catch (Exception ex)
                {
                    // A failed notification/checkpoint must not terminate the
                    // RPC reader or strand the pending session/prompt response.
                    _log($"[OpenCode] Session notification failed: {ex.Message}", null);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log($"[OpenCode] ReadStdout error for {session.Info.Id}: {ex.Message}", null);
        }
    }

    private async Task ReadStderr(ManagedSession session)
    {
        try
        {
            var reader = session.Process.StandardError;
            while (await reader.ReadLineAsync(session.Cts.Token) is { } line)
            {
                if (!string.IsNullOrEmpty(line))
                    _log($"[OpenCode:{session.Info.ProjectName}] {line}", null);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log($"[OpenCode] ReadStderr error for {session.Info.Id}: {ex.Message}", null); }
    }

    // ===== ACP Agent Request Handlers =====

    private async Task HandleAgentRequest(ManagedSession session, string method, JsonElement root)
    {
        try
        {
            switch (method)
            {
                case "session/request_permission":
                    await HandlePermissionRequest(session, root);
                    break;
                case "fs/read_text_file":
                    await HandleFileRead(session, root);
                    break;
                case "fs/write_text_file":
                    await HandleFileWrite(session, root);
                    break;
                default:
                    await RespondToRequestError(session, root, $"Method '{method}' not supported");
                    break;
            }
        }
        catch (Exception ex)
        {
            try { await RespondToRequestError(session, root, ex.Message); }
            catch (Exception logEx) { _log($"[OpenCode] Failed to send error response for {session.Info.Id}: {logEx.Message}", null); }
        }
    }

    /// <summary>
    /// full: the first allow_once option, as before access levels. ask: the request parks as a
    /// permission card whose options follow the request's option kinds. An unattended session
    /// rejects at once and never parks: a parked request with nobody to answer holds the turn,
    /// which is the 24 Sep detached-session deadlock.
    /// </summary>
    private async Task HandlePermissionRequest(ManagedSession session, JsonElement root)
    {
        var @params = root.GetProperty("params");
        var options = @params.GetProperty("options");

        if (session.Info.AccessLevel == SessionAccessLevels.Full)
        {
            string? selectedOptionId = null;
            foreach (var opt in options.EnumerateArray())
            {
                var kind = opt.GetProperty("kind").GetString();
                if (kind == "allow_once" && selectedOptionId == null)
                    selectedOptionId = opt.GetProperty("optionId").GetString();
            }

            if (selectedOptionId != null)
                await RespondToRequest(session, root, new { outcome = new { outcome = "selected", optionId = selectedOptionId } });
            else
                await RespondToRequest(session, root, new { outcome = new { outcome = "cancelled" } });
            return;
        }

        var permission = PermissionFor(@params, session.Info.ProjectPath);
        var requestId = "permission-" + root.GetProperty("id").GetRawText().Trim('"');
        if (session.Info.Unattended)
        {
            _log($"[OpenCode] Session {session.Info.Id} is unattended; rejected {permission.ToolName} ({permission.Summary})", null);
            await RespondToRequest(session, root, PermissionOutcome(options, SessionPermissionDecisions.Deny));
            StreamEvent?.Invoke(session.Info.Id, new OpenCodeStreamEvent
            {
                Type = "permission_denied", Kind = PendingSessionQuestion.PermissionKind, RequestId = requestId,
                ToolName = permission.ToolName, MessageId = permission.ToolUseId, MessageUid = session.CurrentAssistantUid,
                Content = SessionAccessNotices.UnattendedDenial(session.Info.AccessLevel, $"{permission.ToolName} ({permission.Summary})"),
                Permission = permission,
            });
            return;
        }

        var askedAt = DateTimeOffset.UtcNow;
        var pending = new PendingPermission
        {
            RequestId = requestId, Root = root.Clone(), Options = options.Clone(), Permission = permission,
            AskedAt = askedAt, ExpiresAt = askedAt + PermissionTimeout,
        };
        if (!session.PendingPermissions.TryAdd(requestId, pending)) return;
        pending.Expiry = new Timer(_ => _ = ExpirePermissionAsync(session, requestId), null, PermissionTimeout, Timeout.InfiniteTimeSpan);

        _log($"[OpenCode] Session {session.Info.Id} parked on a permission for {permission.ToolName} (request {requestId})", null);
        StreamEvent?.Invoke(session.Info.Id, new OpenCodeStreamEvent
        {
            Type = "question", Kind = PendingSessionQuestion.PermissionKind, RequestId = requestId,
            ToolName = permission.ToolName, ToolInput = permission.Input.ToString(), MessageId = permission.ToolUseId,
            MessageUid = session.CurrentAssistantUid, Permission = permission,
        });
        SessionUpdated?.Invoke(session.Info);
    }

    internal sealed class PendingPermission : IDisposable
    {
        public required string RequestId { get; init; }
        public required JsonElement Root { get; init; }
        public required JsonElement Options { get; init; }
        public required PendingPermissionRequest Permission { get; init; }
        public required DateTimeOffset AskedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public Timer? Expiry { get; set; }
        public void Dispose() => Expiry?.Dispose();
    }

    internal TimeSpan PermissionTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The card: the tool call ACP describes, and the decisions its option kinds allow.</summary>
    internal static PendingPermissionRequest PermissionFor(JsonElement @params, string projectPath)
    {
        var toolCall = @params.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object ? call : default;
        static string? Text(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString() : null;
        var rawInput = toolCall.ValueKind == JsonValueKind.Object && toolCall.TryGetProperty("rawInput", out var raw)
            && raw.ValueKind == JsonValueKind.Object ? raw.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
        var kinds = @params.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().Select(option => Text(option, "kind")).ToHashSet()
            : [];
        var offered = new List<string>();
        if (kinds.Contains("allow_once")) offered.Add(SessionPermissionDecisions.AllowOnce);
        if (kinds.Contains("allow_always")) offered.Add(SessionPermissionDecisions.AllowSession);
        offered.Add(SessionPermissionDecisions.Deny);
        var (summary, description) = PermissionSummaries.Of(
            Text(rawInput, "command") ?? Text(rawInput, "filePath") ?? Text(rawInput, "path") ?? Text(rawInput, "url"),
            Text(toolCall, "title"),
            Text(toolCall, "kind") ?? "Use a tool");
        return new PendingPermissionRequest
        {
            ToolName = Text(toolCall, "kind") ?? "tool",
            ToolUseId = Text(toolCall, "toolCallId"),
            Summary = summary,
            Description = description,
            Input = rawInput,
            Cwd = projectPath,
            Options = offered,
        };
    }

    /// <summary>
    /// The ACP outcome for a decision: allow_once and allow_always options for the two allows,
    /// reject_once (else reject_always) for deny, and a cancelled outcome when the request offers
    /// no matching option.
    /// </summary>
    internal static object PermissionOutcome(JsonElement options, string decision)
    {
        var wanted = decision switch
        {
            SessionPermissionDecisions.AllowOnce => new[] { "allow_once" },
            SessionPermissionDecisions.AllowSession => new[] { "allow_always" },
            _ => new[] { "reject_once", "reject_always" },
        };
        foreach (var kind in wanted)
            foreach (var option in options.EnumerateArray())
                if (option.TryGetProperty("kind", out var k) && k.GetString() == kind
                    && option.TryGetProperty("optionId", out var id) && id.GetString() is { } optionId)
                    return new { outcome = new { outcome = "selected", optionId } };
        return new { outcome = new { outcome = "cancelled" } };
    }

    public IReadOnlyList<PendingSessionQuestion> GetPendingQuestions(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return [];
        return session.PendingPermissions.Values.OrderBy(p => p.AskedAt).Select(p => new PendingSessionQuestion
        {
            RequestId = p.RequestId,
            Kind = PendingSessionQuestion.PermissionKind,
            Permission = p.Permission,
            ToolName = p.Permission.ToolName,
            ToolUseId = p.Permission.ToolUseId,
            Questions = JsonDocument.Parse("[]").RootElement.Clone(),
            Input = p.Permission.Input,
            AskedAt = p.AskedAt,
            ExpiresAt = p.ExpiresAt,
        }).ToArray();
    }

    public QuestionAnswerResult SubmitQuestionAnswer(string sessionId, SessionQuestionAnswer answer)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return QuestionAnswerResult.SessionNotFound;
        if (!session.PendingPermissions.TryGetValue(answer.RequestId, out var peek)) return QuestionAnswerResult.RequestNotFound;
        if (answer.Decision is not { } decision || !peek.Permission.Options.Contains(decision))
            return QuestionAnswerResult.InvalidDecision;
        if (!session.PendingPermissions.TryRemove(answer.RequestId, out var pending)) return QuestionAnswerResult.RequestNotFound;
        pending.Dispose();
        try
        {
            RespondToRequest(session, pending.Root, PermissionOutcome(pending.Options, decision)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _log($"[OpenCode] Failed to answer permission {answer.RequestId} on {sessionId}: {ex.Message}", null);
            return QuestionAnswerResult.Error;
        }
        _log($"[OpenCode] Permission {answer.RequestId} ({pending.Permission.ToolName}) {decision} on session {sessionId}", null);
        ResolvePermission(session, answer.RequestId, decision, decision);
        return decision == SessionPermissionDecisions.Deny ? QuestionAnswerResult.Denied : QuestionAnswerResult.Allowed;
    }

    private async Task ExpirePermissionAsync(ManagedSession session, string requestId)
    {
        if (!session.PendingPermissions.TryRemove(requestId, out var pending)) return;
        pending.Dispose();
        _log($"[OpenCode] Permission {requestId} on session {session.Info.Id} went unanswered for " +
             $"{PermissionTimeout.TotalMinutes:0} minutes, rejecting", null);
        try { await RespondToRequest(session, pending.Root, PermissionOutcome(pending.Options, SessionPermissionDecisions.Deny)); }
        catch (Exception ex) { _log($"[OpenCode] Failed to reject expired permission {requestId}: {ex.Message}", null); }
        ResolvePermission(session, requestId, "timeout", SessionPermissionDecisions.Deny);
    }

    /// <summary>
    /// Drops every parked permission. After session/cancel ACP needs each answered as cancelled;
    /// when the process is gone there is nothing to answer and only the cards are cleared.
    /// </summary>
    private void CancelPendingPermissions(ManagedSession session, string outcome, bool respond)
    {
        foreach (var requestId in session.PendingPermissions.Keys)
        {
            if (!session.PendingPermissions.TryRemove(requestId, out var pending)) continue;
            pending.Dispose();
            if (respond)
            {
                try { RespondToRequest(session, pending.Root, new { outcome = new { outcome = "cancelled" } }).GetAwaiter().GetResult(); }
                catch (Exception ex) { _log($"[OpenCode] Failed to cancel permission {requestId}: {ex.Message}", null); }
            }
            ResolvePermission(session, requestId, outcome);
        }
    }

    /// <summary>Content is the decision (or timeout / cancelled / session_ended); decision is set when one was made or an expiry denied it.</summary>
    private void ResolvePermission(ManagedSession session, string requestId, string outcome, string? decision = null)
    {
        StreamEvent?.Invoke(session.Info.Id, new OpenCodeStreamEvent
        {
            Type = "question_resolved", Kind = PendingSessionQuestion.PermissionKind, RequestId = requestId,
            Content = outcome, Decision = decision, MessageUid = session.CurrentAssistantUid,
        });
        SessionUpdated?.Invoke(session.Info);
    }

    public SessionAccessState? GetAccessState(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session)) return session.Info.Access;
        return _store.FindSession(sessionId) is { } record
            ? new SessionAccessState(record.AccessLevel, record.MaxAccessLevel, record.Unattended, record.AccessLevelBeforePlan,
                record.AccessLevelSource)
            : null;
    }

    /// <summary>
    /// Persists an access state RedCompute already authorized. The level decides how the next
    /// request_permission is answered, so a live change needs nothing sent to OpenCode.
    /// </summary>
    public bool SetAccessState(string sessionId, SessionAccessState state)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            session.Info.Access = state;
            PersistSessionRecord(session.Info);
            SessionUpdated?.Invoke(session.Info);
            return true;
        }
        var record = _store.FindSession(sessionId);
        if (record is null) return false;
        record.AccessLevel = state.AccessLevel;
        record.MaxAccessLevel = state.MaxAccessLevel;
        record.AccessLevelBeforePlan = state.AccessLevelBeforePlan;
        record.Unattended = state.Unattended;
        record.AccessLevelSource = state.AccessLevelSource;
        _store.SaveSession(record);
        return true;
    }

    private async Task HandleFileRead(ManagedSession session, JsonElement root)
    {
        var path = root.GetProperty("params").GetProperty("path").GetString()!;
        try
        {
            EnsureProjectPathAllowed(_host, session.Info.ProjectPath, path);
            var content = await _host.Files.ReadAllTextAsync(_host.Path(path));
            await RespondToRequest(session, root, new { content });
        }
        catch (Exception ex)
        {
            await RespondToRequestError(session, root, ex.Message);
        }
    }

    private async Task HandleFileWrite(ManagedSession session, JsonElement root)
    {
        var @params = root.GetProperty("params");
        var path = @params.GetProperty("path").GetString()!;
        var content = @params.GetProperty("content").GetString()!;
        try
        {
            EnsureProjectPathAllowed(_host, session.Info.ProjectPath, path);
            await _host.Files.WriteAllTextAsync(_host.Path(path), content);
            await RespondToRequest(session, root, new { });
        }
        catch (Exception ex)
        {
            await RespondToRequestError(session, root, ex.Message);
        }
    }

    internal static void EnsureProjectPathAllowed(string projectRoot, string requestedPath)
        => EnsureProjectPathAllowed(LocalExecutionHost.Shared, projectRoot, requestedPath);

    /// <summary>
    /// The path checks are this process's string rules (the host's on node zero); whether a segment
    /// exists and whether it is a link is asked of the host, where the files are.
    /// </summary>
    internal static void EnsureProjectPathAllowed(IExecutionHost host, string projectRoot, string requestedPath)
    {
        if (!Path.IsPathFullyQualified(requestedPath))
            throw new UnauthorizedAccessException("OpenCode filesystem requests must use an absolute path");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var target = Path.GetFullPath(requestedPath);
        var relative = Path.GetRelativePath(root, target);
        if (relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathFullyQualified(relative))
            throw new UnauthorizedAccessException("OpenCode filesystem request is outside the project workspace");

        var current = root;
        if (IsReparsePoint(host, current))
            throw new UnauthorizedAccessException("OpenCode project roots may not be filesystem links");

        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (string.IsNullOrEmpty(segment) || segment == ".") continue;
            current = Path.Combine(current, segment);
            if (!host.Files.FileExists(host.Path(current)) && !host.Files.DirectoryExists(host.Path(current))) break;
            if (IsReparsePoint(host, current))
                throw new UnauthorizedAccessException("OpenCode filesystem requests may not traverse filesystem links");
        }
    }

    private static bool IsReparsePoint(IExecutionHost host, string path) =>
        (host.Files.GetAttributes(host.Path(path)) & FileAttributes.ReparsePoint) != 0;

    private void SeedKnownNativeParts(ManagedSession session, string providerSessionId)
    {
        try
        {
            foreach (var part in _nativeSessionReader.GetCompletedAssistantParts(providerSessionId))
            {
                session.KnownNativePartIds.Add(part.Id);
                session.FinalizedProviderMessageIds.Add(part.MessageId);
                if (part.CallId != null) session.FinalizedProviderMessageIds.Add(part.CallId);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Cannot establish the OpenCode transcript baseline for {providerSessionId}", ex);
        }
    }

    internal void HandleLiveChunk(ManagedSession session, string type, string content, string? messageId)
    {
        if (session.Info.Status != "Active" || string.IsNullOrEmpty(messageId)) return;

        // The first chunk of a new native message is a semantic boundary. Save
        // completed predecessors before allocating any events for the new step.
        lock (session.TurnStateLock)
        {
            if (session.PendingCheckpoint || !session.MessageVisibility.ContainsKey(messageId))
            {
                try { ReconcileAvailableParts(session); }
                catch (Exception ex)
                {
                    session.DeferredLiveChunks.Add((type, content, messageId));
                    _log($"[OpenCode] Deferring live chunk until transcript checkpoint recovers: {ex.Message}", null);
                    return;
                }
            }
            foreach (var chunk in session.DeferredLiveChunks)
                ProjectLiveChunk(session, chunk.Type, chunk.Content, chunk.MessageId);
            session.DeferredLiveChunks.Clear();
            ProjectLiveChunk(session, type, content, messageId);
        }
    }

    private void ProjectLiveChunk(ManagedSession session, string type, string content, string messageId)
    {
        OpenCodeNativeMessageVisibility visibility;
        lock (session.TurnStateLock)
        {
            if (session.FinalizedProviderMessageIds.Contains(messageId)) return;
            session.MessageVisibility.TryGetValue(messageId, out visibility);
        }

        if (visibility == OpenCodeNativeMessageVisibility.Missing)
        {
            try
            {
                visibility = _nativeSessionReader.GetMessageVisibility(session.AcpSessionId!, messageId);
                if (visibility != OpenCodeNativeMessageVisibility.Missing)
                    lock (session.TurnStateLock)
                        session.MessageVisibility[messageId] = visibility;
            }
            catch (Exception ex)
            {
                _log($"[OpenCode] Failed to classify provider message {messageId}: {ex.Message}", null);
                return;
            }
        }

        if (visibility != OpenCodeNativeMessageVisibility.Visible) return;

        lock (session.TurnStateLock)
        {
            if (session.FinalizedProviderMessageIds.Contains(messageId)) return;
            var key = (messageId, type);
            if (!session.StreamedContent.TryGetValue(key, out var streamed))
                session.StreamedContent[key] = streamed = new StringBuilder();
            streamed.Append(content);
            EmitLive(session, new OpenCodeStreamEvent
            {
                Type = type,
                Content = content,
                IsPartial = true,
                MessageId = messageId,
            });
        }
    }

    internal async Task ReconcileCompletedTurn(ManagedSession session)
    {
        if (string.IsNullOrEmpty(session.AcpSessionId))
            throw new InvalidOperationException("OpenCode session has no provider session ID");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (true)
        {
            ReconcileAvailableParts(session);
            lock (session.TurnStateLock)
                if (session.HasCompletedTerminalMessage) return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("OpenCode native completion did not settle within 5 seconds of end_turn");
            await Task.Delay(25, session.Cts.Token);
        }
    }

    internal void ReconcileAvailableParts(ManagedSession session)
    {
        if (string.IsNullOrEmpty(session.AcpSessionId)) return;
        lock (session.TurnStateLock)
        {
            try
            {
                ReconcileNativeParts(session, _nativeSessionReader.GetCompletedAssistantParts(session.AcpSessionId));
                session.PendingCheckpoint = false;
            }
            catch
            {
                session.PendingCheckpoint = true;
                throw;
            }
        }
    }

    private void ReconcileNativeParts(ManagedSession session, IReadOnlyList<OpenCodeNativePart> snapshot)
    {
        List<OpenCodeNativePart> completed;
        var suffixEvents = new List<OpenCodeStreamEvent>();
        var records = new List<OpenCodeMessageRecord>();
        var messageUid = session.CurrentAssistantUid ??= Guid.NewGuid().ToString("N");

        lock (session.TurnStateLock)
        {
            completed = snapshot.Where(part => !session.KnownNativePartIds.Contains(part.Id)).ToList();
            if (completed.Count == 0) return;

            foreach (var group in completed
                         .Where(part => part.Type is "text" or "reasoning")
                         .GroupBy(part => (part.MessageId, EventType: part.Type == "reasoning" ? "thinking" : "text")))
            {
                var authoritative = string.Concat(group.Select(part => part.Text));
                var key = (group.Key.MessageId, group.Key.EventType);
                var delivered = session.StreamedContent.TryGetValue(key, out var streamed)
                    ? streamed.ToString()
                    : string.Empty;
                if (MissingLiveSuffix(authoritative, delivered) is { Length: > 0 } suffix)
                {
                    suffixEvents.Add(new OpenCodeStreamEvent
                    {
                        Type = group.Key.EventType,
                        Content = suffix,
                        IsPartial = true,
                        MessageId = group.Key.MessageId,
                    });
                }
                else if (!string.Equals(authoritative, delivered, StringComparison.Ordinal))
                {
                    _log($"[OpenCode] Live/native content diverged for {session.Info.Id}/{group.Key.MessageId}; durable native content wins", null);
                }
            }

            foreach (var part in completed)
            {
                if (part.Type == "tool")
                {
                    var toolMessageId = part.CallId ?? part.MessageId;
                    if (!session.StreamedContent.ContainsKey((toolMessageId, "tool_use")))
                    {
                        suffixEvents.Add(new OpenCodeStreamEvent
                        {
                            Type = "tool_use",
                            ToolName = part.ToolName,
                            ToolInput = ParseJsonOrString(part.ToolInput),
                            MessageId = toolMessageId,
                        });
                    }
                    // Completed tool results are published by the checkpoint
                    // writer with their durable stamp, after the entire prefix.
                    records.Add(ToMessageRecord(session, part, "tool_use", messageUid));
                    records.Add(ToMessageRecord(session, part, "tool_result", messageUid));
                }
                else
                {
                    records.Add(ToMessageRecord(session, part,
                        part.Type == "reasoning" ? "thinking" : "text", messageUid));
                }
            }
        }

        foreach (var evt in suffixEvents)
        {
            EmitLive(session, evt);
            var key = (evt.MessageId!, evt.Type);
            if (!session.StreamedContent.TryGetValue(key, out var streamed))
                session.StreamedContent[key] = streamed = new StringBuilder();
            if (evt.Content is { } content) streamed.Append(content);
        }
        _store.AddMessages(records);
        // Only acknowledged checkpoints suppress later ACP duplicates. A failed
        // mirror can retry the same locally persisted native IDs.
        foreach (var part in completed)
        {
            session.KnownNativePartIds.Add(part.Id);
            session.FinalizedProviderMessageIds.Add(part.MessageId);
            if (part.CallId != null)
            {
                session.FinalizedProviderMessageIds.Add(part.CallId);
                session.PendingToolAttachments.Remove(part.CallId);
            }
            session.HasCompletedTerminalMessage |= part.IsTerminalMessage;
        }
    }

    private static OpenCodeMessageRecord ToMessageRecord(
        ManagedSession session, OpenCodeNativePart part, string eventType, string messageUid) => new()
    {
        SessionId = session.Info.Id,
        Role = "assistant",
        EventType = eventType,
        Content = eventType is "text" or "thinking" ? part.Text : eventType == "tool_result" ? part.ToolResult : null,
        ToolName = eventType is "tool_use" or "tool_result" ? part.ToolName : null,
        ToolInput = eventType == "tool_use" ? part.ToolInput : null,
        ToolResult = eventType == "tool_result" ? part.ToolResult : null,
        MessageId = part.Type == "tool" ? part.CallId ?? part.MessageId : part.MessageId,
        MessageUid = messageUid,
        ProviderPartId = part.Id,
        AttachmentsJson = eventType == "tool_result" && part.CallId is { } callId
            && session.PendingToolAttachments.TryGetValue(callId, out var attachments)
                ? JsonSerializer.Serialize(attachments) : null,
        Timestamp = part.Timestamp,
    };

    private static object? ParseJsonOrString(string? value)
    {
        if (value == null) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return value;
        }
    }

    internal static string? MissingLiveSuffix(string authoritative, string delivered) =>
        authoritative.StartsWith(delivered, StringComparison.Ordinal)
            ? authoritative[delivered.Length..]
            : null;

    // ===== Session Update Notification Handler =====

    internal void HandleSessionUpdate(ManagedSession session, JsonElement @params)
    {
        if (!@params.TryGetProperty("update", out var update)) return;
        if (session.IsLoadingHistory) return;

        var updateType = update.TryGetProperty("sessionUpdate", out var ut) ? ut.GetString() : null;

        // Debug: log unknown sessionUpdate types to catch reasoning events from non-Claude providers
        var knownTypes = new HashSet<string> { "agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call_update" };
        if (updateType != null && !knownTypes.Contains(updateType))
        {
            _log($"[OpenCode] Unknown sessionUpdate type: {updateType} - {update}", null);
        }

        switch (updateType)
        {
            case "agent_message_chunk":
            {
                var text = update.TryGetProperty("content", out var c) && c.TryGetProperty("text", out var t)
                    ? t.GetString() : null;
                if (text != null)
                {
                    HandleLiveChunk(session, "text", text,
                        update.TryGetProperty("messageId", out var mid) ? mid.GetString() : null);
                }
                break;
            }
            case "agent_thought_chunk":
            {
                var text = update.TryGetProperty("content", out var c) && c.TryGetProperty("text", out var t)
                    ? t.GetString() : null;
                if (text != null)
                {
                    HandleLiveChunk(session, "thinking", text,
                        update.TryGetProperty("messageId", out var mid) ? mid.GetString() : null);
                }
                break;
            }
            case "tool_call":
            {
                var toolName = update.TryGetProperty("title", out var title) ? title.GetString() : null;
                var toolCallId = update.TryGetProperty("toolCallId", out var tcid) ? tcid.GetString() : null;
                object? input = update.TryGetProperty("rawInput", out var ri) ? ri.Clone() : null;
                lock (session.TurnStateLock)
                {
                    if (toolCallId != null && session.FinalizedProviderMessageIds.Contains(toolCallId)) break;
                    if (toolCallId != null)
                        session.StreamedContent.TryAdd((toolCallId, "tool_use"), new StringBuilder());
                    EmitLive(session, new OpenCodeStreamEvent { Type = "tool_use", ToolName = toolName, ToolInput = input, MessageId = toolCallId });
                }
                break;
            }
            case "tool_call_update":
            {
                var status = update.TryGetProperty("status", out var s) ? s.GetString() : null;
                var toolCallId = update.TryGetProperty("toolCallId", out var tcid) ? tcid.GetString() : null;

                if (status is "completed" or "failed")
                {
                    lock (session.TurnStateLock)
                        if (toolCallId != null && session.FinalizedProviderMessageIds.Contains(toolCallId)) break;
                    var attachments = new List<OpenCodeAttachment>();
                    if (update.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in contentArr.EnumerateArray())
                        {
                            if (item.TryGetProperty("type", out var itemType) && itemType.GetString() == "content"
                                && item.TryGetProperty("content", out var innerContent))
                            {
                                if (innerContent.TryGetProperty("type", out var ct) && ct.GetString() == "image")
                                {
                                    var mimeType = innerContent.TryGetProperty("mimeType", out var mt) ? mt.GetString() : null;
                                    var data = innerContent.TryGetProperty("data", out var d) ? d.GetString() : null;
                                    if (mimeType != null && data != null)
                                    {
                                        attachments.Add(new OpenCodeAttachment
                                        {
                                            Type = "image",
                                            MimeType = mimeType,
                                            Data = data
                                        });
                                    }
                                }
                            }
                        }
                    }

                    lock (session.TurnStateLock)
                    {
                        if (toolCallId != null && attachments.Count > 0)
                            session.PendingToolAttachments[toolCallId] = attachments;
                        // ACP output may precede native message completion. Keep
                        // its attachments, but let native completed parts own the
                        // canonical output and publish it with its full prefix.
                        ReconcileAvailableParts(session);
                    }
                }
                break;
            }
            case "usage_update":
            {
                if (update.TryGetProperty("cost", out var cost) && cost.TryGetProperty("amount", out var amount))
                    session.Info.CostUsd = amount.GetDouble();
                if (update.TryGetProperty("used", out var used))
                    session.Info.InputTokens = used.GetInt32();
                if (update.TryGetProperty("generated", out var generated))
                    session.Info.OutputTokens = generated.GetInt32();
                if (update.TryGetProperty("size", out var size))
                    session.Info.ContextWindow = size.GetInt32();
                PersistSessionRecord(session.Info);
                SessionUpdated?.Invoke(session.Info);
                break;
            }
            case "session_info_update":
            {
                if (update.TryGetProperty("title", out var title))
                    session.Info.Title = title.GetString();
                SessionUpdated?.Invoke(session.Info);
                break;
            }
        }
    }

    private void EmitLive(ManagedSession session, OpenCodeStreamEvent evt)
    {
        if (evt.Type is "status" or "error")
            session.CurrentAssistantUid = null;
        else
            evt.MessageUid = session.CurrentAssistantUid ??= Guid.NewGuid().ToString("N");

        StreamEvent?.Invoke(session.Info.Id, evt);
        session.MessageHistory.Add(evt);
        if (session.MessageHistory.Count > 500)
            session.MessageHistory.RemoveRange(0, session.MessageHistory.Count - 400);
    }

    // ===== Process Lifecycle =====

    private void OnProcessExited(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session)) return;
        CancelPendingPermissions(session, "session_ended", respond: false);

        // The host knows before it raises Exited that the cgroup's memory ceiling ended the process.
        // Stopped with memory_limit, never Error: Error sessions are resumed by the presence heartbeat.
        var memoryMessage = session.Process.ContainmentEnd is { Kind: ContainmentEndKind.MemoryLimit, Message: { Length: > 0 } text } ? text : null;
        if (memoryMessage is not null)
        {
            _log($"[OpenCode] ACP process exited for session {sessionId}; stopped for memory ({SessionStopReasons.MemoryLimit})", null);
            session.Info.Status = "Stopped";
            session.Info.StopReason = SessionStopReasons.MemoryLimit;
            session.Info.StoppedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            _log($"[OpenCode] ACP process exited unexpectedly for session {sessionId}", null);
            session.Info.Status = "Error";
            session.Info.StopReason = "process_exited";
        }
        session.Info.ProcessId = null;

        foreach (var (_, tcs) in session.PendingRequests)
            tcs.TrySetException(new Exception("ACP process exited"));
        session.PendingRequests.Clear();

        CleanupSessionResources(session);

        if (session.Info.JobId.HasValue)
            _jobTracker.MarkFailed(session.Info.JobId.Value, memoryMessage ?? "OpenCode ACP process exited unexpectedly");
        PersistSessionRecord(session.Info);

        if (memoryMessage is not null)
            StreamEvent?.Invoke(sessionId, new OpenCodeStreamEvent { Type = "error", Content = memoryMessage });
        SessionEnded?.Invoke(sessionId, "error");
    }

    private void CleanupSessionResources(ManagedSession session)
    {
        try { session.Cts.Cancel(); } catch (ObjectDisposedException) { }
        try { session.Process.Kill(entireProcessTree: true); } catch { }
        try { session.Process.Dispose(); } catch { }
    }

    private void CompleteSessionJob(ManagedSession session)
    {
        if (!session.Info.JobId.HasValue) return;
        var resultJson = JsonSerializer.Serialize(new
        {
            sessionId = session.Info.Id,
            messageCount = session.Info.MessageCount,
            model = session.Info.Model,
        });
        _jobTracker.MarkCompleted(session.Info.JobId.Value, resultJson: resultJson, costUsd: session.Info.CostUsd);
    }

    private void RefreshPromptCache(ManagedSession session)
    {
        if (session.AcpSessionId is not { } nativeSessionId) return;
        try
        {
            session.Info.PromptCache = _nativeSessionReader.ReadPromptCache(nativeSessionId);
        }
        catch (Exception ex)
        {
            if (session.Info.PromptCache is { } previous)
                session.Info.PromptCache = previous with { Partial = true, LatestRequest = null };
            _log($"[OpenCode] Prompt cache unavailable for {session.Info.Id}: {ex.GetType().Name}", null);
        }
    }

    private void PersistSessionRecord(OpenCodeSessionInfo info)
    {
        var record = new OpenCodeSessionRecord
        {
            Id = info.Id,
            ProjectName = info.ProjectName,
            ProjectPath = info.ProjectPath,
            Placement = info.Placement,
            ScratchDirectory = info.ScratchDirectory,
            RepositoryId = info.RepositoryId,
            Status = info.Status,
            StopReason = info.StopReason,
            StoppedAt = info.StoppedAt,
            StartedAt = info.StartedAt,
            Model = info.Model,
            Title = info.Title,
            MessageCount = info.MessageCount,
            CostUsd = info.CostUsd,
            InputTokens = info.InputTokens,
            PromptCache = info.PromptCache,
            OutputTokens = info.OutputTokens,
            ContextWindow = info.ContextWindow,
            JobId = info.JobId,
            OpenCodeSessionId = info.OpenCodeSessionId,
            Effort = info.Effort,
            InferenceModelsJson = info.InferenceModels is { } options ? JsonSerializer.Serialize(options) : null,
            InferenceSettingsPinned = info.InferenceSettingsPinned,
            QualityTier = info.QualityTier,
            ProviderEntity = info.ProviderEntity,
            Source = info.Source,
            UserId = info.UserId,
            UserName = info.UserName,
            UserAvatarUrl = info.UserAvatarUrl,
            ProcessId = info.ProcessId,
            LastActivity = DateTimeOffset.UtcNow,
            DeveloperInstructions = info.DeveloperInstructions,
            AccessLevel = info.AccessLevel,
            MaxAccessLevel = info.MaxAccessLevel,
            AccessLevelBeforePlan = info.AccessLevelBeforePlan,
            Unattended = info.Unattended,
            AccessLevelSource = info.AccessLevelSource,
        };
        _store.SaveSession(record);
        // The store stamped the row's node at insert and keeps it after: the info reports that.
        info.NodeId = record.NodeId;
        info.Placement = record.Placement;
    }

    private void TryKillByPid(int? pid)
        => _host.Processes.TryKillRecorded(pid, "opencode", m => _log($"[OpenCode] {m}", null));

    private bool ProjectPathExists(string path) => _host.Files.DirectoryExists(_host.Path(path));

    // ===== Stateless Execution (unchanged) =====

    public record ExecuteResult(bool Success, string? Text, string? StreamOutput, string? Model,
                                int InputTokens, int OutputTokens, double? CostUsd, string? Error);

    public async Task<ExecuteResult> ExecuteAsync(
        string prompt, string? container, string? workingDir,
        string? model, int timeout,
        CancellationToken ct,
        string? streamKey = null,
        Dictionary<string, string>? env = null, string? providerEntity = null, string? effort = null)
    {
        var profile = providerEntity is null ? null : _resolveSharedProfile?.Invoke(providerEntity);
        var useDocker = !string.IsNullOrWhiteSpace(container);
        if (useDocker && profile is not null)
            return new ExecuteResult(false, null, null, null, 0, 0, null,
                "Vaulted OpenCode provider profiles require a host-local process.");

        if (useDocker && !string.IsNullOrWhiteSpace(_config.OpenCodeDataHome))
            return new ExecuteResult(false, null, null, null, 0, 0, null,
                "OpenCodeDataHome is not supported for Docker execution");

        await using var acceleratorLease = await AcquireForModelAsync(model ?? profile?.Model ?? _config.Model, ct);
        return await CliVersionManager.RunWhenInstallIdleAsync(
            spawned => ExecuteCoreAsync(prompt, container, workingDir, model, timeout, ct, streamKey, env,
                useDocker, profile, effort, spawned), ct);
    }

    private async Task<ExecuteResult> ExecuteCoreAsync(
        string prompt, string? container, string? workingDir, string? model, int timeout,
        CancellationToken ct, string? streamKey, Dictionary<string, string>? env, bool useDocker,
        ProviderConfig? profile, string? effort, Action spawned)
    {
        string fileName;
        List<string> arguments;
        HostPath? directory = null;
        Dictionary<string, string>? environment = null;
        if (useDocker)
        {
            // docker exec carries the directory and variables as its own arguments.
            fileName = DockerExecHelper.FileName;
            arguments = DockerExecHelper.ExecArguments(container!, "opencode", workingDir, env);
        }
        else
        {
            var opencodePath = ResolveOpenCodePath();
            if (opencodePath == null)
                return new ExecuteResult(false, null, null, null, 0, 0, null,
                    "Could not find 'opencode' CLI. Install opencode or set OpenCodePath in config.");
            fileName = opencodePath;
            arguments = [];
            if (!string.IsNullOrWhiteSpace(workingDir))
                directory = _host.Path(workingDir);
            environment = NewEnvironment(_host);
            if (env is not null)
                foreach (var (k, v) in env)
                    environment[k] = v;
            ApplyConfiguredDataHome(_host, environment, _config.OpenCodeDataHome);
            if (profile is not null)
            {
                var applied = OpenCodeProviderProfile.Apply(_host, environment, profile, model, effort);
                if (applied.Error is not null)
                    return new ExecuteResult(false, null, null, null, 0, 0, null, applied.Error);
                model = applied.Model;
            }
        }

        BuildExecArgs(arguments, model);
        if (profile is not null && !string.IsNullOrWhiteSpace(effort))
        {
            arguments.Add("--variant");
            arguments.Add(effort);
        }

        var sw = Stopwatch.StartNew();
        // Every stream piped, all three UTF-8 (stdin included, as it always was), no window,
        // contained as a session under ExecOwner.
        using var process = LaunchExecProcess(new HostSpawnSpec
        {
            FileName = fileName,
            ArgumentList = arguments,
            WorkingDirectory = directory,
            EnvironmentOverlay = environment,
            StandardInput = StdioMode.Pipe,
            StandardOutput = StdioMode.Pipe,
            StandardError = StdioMode.Pipe,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            UseShellExecute = false,
            Containment = ContainmentMode.Session,
            OwnerLabel = ExecOwner,
        });
        if (process == null)
            return new ExecuteResult(false, null, null, null, 0, 0, null, "Failed to start opencode process");
        spawned();
        if (streamKey != null)
            _runningProcesses[streamKey] = process;
        _log($"[OpenCode] Process started in {sw.ElapsedMilliseconds}ms", null);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        try
        {
            await WritePromptAsync(process.StandardInput, prompt, timeoutCts.Token);
            process.StandardInput.Close();

            var stdoutBuilder = new StringBuilder();
            var stderrBuilder = new StringBuilder();
            var sessionId = streamKey ?? Guid.NewGuid().ToString("N")[..12];
            var messages = new List<OpenCodeMessageRecord>();
            string? turnUid = null;

            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(timeoutCts.Token)) != null)
            {
                stdoutBuilder.AppendLine(line);

                try
                {
                    var events = ParseStreamLine(line);
                    foreach (var evt in events)
                    {
                        StreamEvent?.Invoke(sessionId, evt);
                        turnUid ??= evt.MessageId;
                        if (string.IsNullOrWhiteSpace(evt.ProviderPartId)
                            || string.IsNullOrWhiteSpace(turnUid))
                            continue;
                        messages.Add(new OpenCodeMessageRecord
                        {
                            SessionId = sessionId,
                            Role = evt.Type is "tool_result" ? "user" : "assistant",
                            EventType = evt.Type,
                            Content = evt.Content,
                            ToolName = evt.ToolName,
                            ToolInput = evt.ToolInput is string s ? s : evt.ToolInput != null ? JsonSerializer.Serialize(evt.ToolInput) : null,
                            ToolResult = evt.ToolResult,
                            MessageId = evt.MessageId,
                            MessageUid = turnUid,
                            ProviderPartId = evt.ProviderPartId,
                            Timestamp = DateTimeOffset.UtcNow,
                            AttachmentsJson = evt.Attachments != null && evt.Attachments.Count > 0 ? JsonSerializer.Serialize(evt.Attachments) : null,
                        });
                    }
                }
                catch (JsonException) { }
            }

            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stderr = await stderrTask;
            if (!string.IsNullOrEmpty(stderr))
                stderrBuilder.Append(stderr);

            await process.WaitForExitAsync(timeoutCts.Token);

            if (streamKey != null) _runningProcesses.TryRemove(streamKey, out _);

            var stdout = stdoutBuilder.ToString();
            var result = ParseOutput(stdout, model);

            if (messages.Count > 0)
                _store.AddMessages(messages);

            return result;
        }
        catch (OperationCanceledException)
        {
            if (streamKey != null) _runningProcesses.TryRemove(streamKey, out _);
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    internal static bool IsLocalAcceleratorModel(string? model)
        => model?.StartsWith("ollama/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// An empty set of variables to lay over the inherited environment, keyed as the host keys its
    /// environment (as <c>ProcessStartInfo.Environment</c> does: case-insensitive on Windows).
    /// </summary>
    internal static Dictionary<string, string> NewEnvironment(IExecutionHost host)
        => new(host.Platform.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static void ApplyConfiguredDataHome(IExecutionHost host, IDictionary<string, string> environment,
        string? configuredDataHome)
    {
        if (OpenCodeNativeSessionReader.NormalizeConfiguredDataHome(host, configuredDataHome) is { } dataHome)
            environment["XDG_DATA_HOME"] = dataHome;
    }

    private async ValueTask<IAsyncDisposable?> AcquireForModelAsync(string? model, CancellationToken ct)
    {
        if (_acceleratorAdmission is null || !IsLocalAcceleratorModel(model))
            return null;
        return await _acceleratorAdmission.AcquireAsync(
            new AcceleratorWorkload(_config.AcceleratorId, "ollama", $"OpenCode {model}"), ct);
    }

    internal void BuildExecArgs(List<string> arguments, string? model)
    {
        arguments.Add("run");
        arguments.Add("--format");
        arguments.Add("json");
        // OpenCode's non-interactive permission switch is --auto. The old Claude-style
        // flag was silently ignored, which allowed detached executions (and especially
        // their subagents) to block forever on an approval prompt nobody could answer.
        arguments.Add("--auto");

        var resolvedModel = model ?? _config.Model;
        if (!string.IsNullOrEmpty(resolvedModel))
        {
            arguments.Add("-m");
            arguments.Add(resolvedModel);
        }

    }

    internal static async Task WritePromptAsync(TextWriter standardInput, string prompt, CancellationToken ct)
    {
        await standardInput.WriteAsync(prompt.AsMemory(), ct);
        await standardInput.FlushAsync(ct);
    }

    internal static List<OpenCodeStreamEvent> ParseStreamLine(string line)
    {
        var events = new List<OpenCodeStreamEvent>();
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

        // opencode v1.17+ nests the payload in "part"
        JsonElement part = default;
        var hasPart = root.TryGetProperty("part", out part) && part.ValueKind == JsonValueKind.Object;

        string? GetString(params string[][] paths)
        {
            foreach (var p in paths)
            {
                JsonElement cur = root;
                var ok = true;
                foreach (var seg in p)
                {
                    if (!cur.TryGetProperty(seg, out cur)) { ok = false; break; }
                }
                if (ok && cur.ValueKind == JsonValueKind.String)
                    return cur.GetString();
            }
            return null;
        }

        bool TryGetObject(string[] path, out JsonElement result)
        {
            result = default;
            JsonElement cur = root;
            foreach (var seg in path)
            {
                if (!cur.TryGetProperty(seg, out cur)) return false;
            }
            result = cur;
            return true;
        }

        switch (type)
        {
            case "text":
            case "content":
            {
                var content = GetString(
                    new[] { "part", "text" },
                    new[] { "content" },
                    new[] { "text" });
                if (!string.IsNullOrEmpty(content))
                    events.Add(new OpenCodeStreamEvent { Type = "text", Content = content });
                break;
            }
            case "thinking":
            case "reasoning":
            {
                var content = GetString(
                    new[] { "part", "text" },
                    new[] { "content" },
                    new[] { "thinking" });
                if (!string.IsNullOrEmpty(content))
                    events.Add(new OpenCodeStreamEvent { Type = "thinking", Content = content });
                break;
            }
            case "tool_use":
            case "tool_call":
            {
                var toolName = GetString(
                    new[] { "part", "tool" },
                    new[] { "name" },
                    new[] { "tool" });
                object? input = null;
                if (TryGetObject(new[] { "part", "state", "input" }, out var i)) input = i.Clone();
                else if (TryGetObject(new[] { "input" }, out i)) input = i.Clone();
                else if (TryGetObject(new[] { "arguments" }, out i)) input = i.Clone();
                events.Add(new OpenCodeStreamEvent { Type = "tool_use", ToolName = toolName, ToolInput = input });
                break;
            }
            case "tool_result":
            {
                var content = GetString(
                    new[] { "part", "text" },
                    new[] { "content" },
                    new[] { "output" });

                var attachments = new List<OpenCodeAttachment>();
                JsonElement atts;
                if (TryGetObject(new[] { "attachments" }, out atts) && atts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in atts.EnumerateArray())
                    {
                        var mime = a.TryGetProperty("mime", out var mimeEl) ? mimeEl.GetString() : a.TryGetProperty("mimeType", out var mt) ? mt.GetString() : null;
                        var data = a.TryGetProperty("data", out var d) ? d.GetString() : null;
                        var url = a.TryGetProperty("url", out var u) ? u.GetString() : null;
                        if (url != null && url.StartsWith("data:") && data == null)
                        {
                            var match = System.Text.RegularExpressions.Regex.Match(url, @"^data:([^;,]+)(?:;[^,]*)*;base64,(.*)$");
                            if (match.Success)
                            {
                                mime ??= match.Groups[1].Value;
                                data = match.Groups[2].Value;
                            }
                        }
                        if (mime != null && data != null)
                            attachments.Add(new OpenCodeAttachment { Type = "image", MimeType = mime, Data = data, Url = url });
                    }
                }

                events.Add(new OpenCodeStreamEvent { Type = "tool_result", Content = content, ToolResult = content, Attachments = attachments.Count > 0 ? attachments : null });
                break;
            }
            case "assistant":
            {
                var content = GetString(
                    new[] { "part", "text" },
                    new[] { "message", "content" });
                if (content == null && root.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var mc))
                    content = ExtractTextFromContent(mc);
                if (!string.IsNullOrEmpty(content))
                    events.Add(new OpenCodeStreamEvent { Type = "text", Content = content });
                break;
            }
            case "error":
            {
                var message = GetString(
                    new[] { "part", "text" },
                    new[] { "message" },
                    new[] { "error" });
                events.Add(new OpenCodeStreamEvent { Type = "error", Content = message });
                break;
            }
            case "status":
            {
                var status = GetString(new[] { "status" });
                events.Add(new OpenCodeStreamEvent { Type = "status", Content = status });
                break;
            }
        }

        var providerPartId = GetString(new[] { "part", "id" }, new[] { "id" });
        var messageId = GetString(
            new[] { "part", "messageID" },
            new[] { "part", "messageId" },
            new[] { "messageID" },
            new[] { "messageId" });
        foreach (var evt in events)
        {
            evt.ProviderPartId = providerPartId;
            evt.MessageId = messageId;
        }

        return events;
    }

    private static string? ExtractTextFromContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var bt) && bt.GetString() == "text"
                    && block.TryGetProperty("text", out var txt))
                    sb.Append(txt.GetString());
                else if (block.TryGetProperty("text", out var txt2))
                    sb.Append(txt2.GetString());
            }
            var text = sb.ToString();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        return null;
    }

    private ExecuteResult ParseOutput(string stdout, string? requestedModel)
    {
        var lastText = "";
        var hadToolUse = false;
        var inputTokens = 0;
        var outputTokens = 0;
        double? costUsd = null;
        string? actualModel = requestedModel;

        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var evtType = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                // Parse usage from step_finish events
                if (evtType == "step_finish")
                {
                    if (root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object)
                    {
                        if (part.TryGetProperty("tokens", out var tokens))
                        {
                            if (tokens.TryGetProperty("input", out var it)) inputTokens += it.GetInt32();
                            if (tokens.TryGetProperty("output", out var ot)) outputTokens += ot.GetInt32();
                        }
                        if (part.TryGetProperty("cost", out var cost)) costUsd = (costUsd ?? 0) + cost.GetDouble();
                    }
                }

                // Legacy usage event fallback
                if (evtType is "usage" or "turn.completed")
                {
                    var usage = root.TryGetProperty("usage", out var u) ? u : root;
                    if (usage.TryGetProperty("input_tokens", out var it)) inputTokens += it.GetInt32();
                    if (usage.TryGetProperty("output_tokens", out var ot)) outputTokens += ot.GetInt32();
                    if (root.TryGetProperty("cost_usd", out var cost) || root.TryGetProperty("cost", out cost))
                        costUsd = (costUsd ?? 0) + cost.GetDouble();
                }

                var events = ParseStreamLine(line);
                foreach (var e in events)
                {
                    if (e.Type == "text" && !string.IsNullOrEmpty(e.Content))
                        lastText = e.Content;
                    if (e.Type == "tool_use")
                        hadToolUse = true;
                }

                if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                    actualModel = m.GetString() ?? requestedModel;
            }
            catch (JsonException) { }
        }

        var success = !string.IsNullOrEmpty(lastText) || hadToolUse;
        return new ExecuteResult(
            success,
            string.IsNullOrEmpty(lastText) && !hadToolUse ? "No response generated" : lastText,
            stdout,
            actualModel, inputTokens, outputTokens, costUsd,
            success ? null : "No output in stream");
    }

    // ===== Query Methods =====

    public List<OpenCodeSessionInfo> GetSessions(int limit = 20, bool includeDismissed = false)
    {
        var activeSessions = _sessions.Values.Select(s => s.Info).ToList();
        var activeIds = activeSessions.Select(s => s.Id).ToHashSet();
        var dbSessions = _store.GetRecentSessions(activeIds, limit, includeDismissed);

        return activeSessions
            .Concat(dbSessions.Select(ToSessionInfo))
            .OrderByDescending(s => s.StartedAt)
            .Take(limit)
            .ToList();
    }

    public (OpenCodeSessionInfo? info, List<OpenCodeMessageRecord> messages) GetSession(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var managed))
            return (managed.Info, _store.GetMessages(sessionId));

        var record = _store.FindSession(sessionId);
        if (record == null) return (null, new());
        return (ToSessionInfo(record), _store.GetMessages(sessionId));
    }

    /// <summary>
    /// <see cref="GetSession"/>'s Info without the messages: the same live object or the same
    /// mapping of the session row. No field of it is derived from messages.
    /// </summary>
    public OpenCodeSessionInfo? GetSessionInfo(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var managed))
            return managed.Info;
        return _store.FindSession(sessionId) is { } record ? ToSessionInfo(record) : null;
    }

    public (OpenCodeSessionInfo? info, List<OpenCodeMessageRecord> messages) GetSessionByJobId(Guid jobId)
    {
        var managed = _sessions.Values.FirstOrDefault(s => s.Info.JobId == jobId);
        if (managed != null)
            return (managed.Info, _store.GetMessages(managed.Info.Id));

        var record = _store.FindSessionByJobId(jobId);
        if (record == null) return (null, new());
        return (ToSessionInfo(record), _store.GetMessages(record.Id));
    }

    public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds)
    {
        var result = _store.GetSessionStatusesByJobIds(jobIds);
        foreach (var session in _sessions.Values)
        {
            if (session.Info.JobId.HasValue)
                result[session.Info.JobId.Value] = session.Info.Status;
        }
        return result;
    }

    public void DismissSession(string sessionId) => _store.DismissSession(sessionId);

    public bool RestoreSession(string sessionId)
    {
        var record = _store.FindSession(sessionId);
        if (record == null) return false;
        if (!record.Dismissed) return true;
        record.Dismissed = false;
        _store.SaveSession(record);
        return true;
    }

    // ===== Process Management =====

    private CliProviderSessionState GetCliSessionState()
    {
        // Every resident ACP process uses the package, including an idle session that can
        // accept a new turn. The normal session parking path remains responsible for it.
        var sessions = _sessions.Values.ToArray();
        var ownedProcessIds = sessions.Select(session => session.Info.ProcessId).OfType<int>().ToArray();
        return new CliProviderSessionState(sessions.Length, [], ownedProcessIds);
    }

    public void CancelExecution(string key)
    {
        if (_sessions.TryGetValue(key, out _))
        {
            ForceKill(key);
            return;
        }

        if (_runningProcesses.TryRemove(key, out var process))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
        }
    }

    public async Task StopAllAsync()
    {
        var sessionIds = _sessions.Keys.ToList();
        foreach (var id in sessionIds)
            await StopSession(id);

        foreach (var key in _runningProcesses.Keys.ToList())
            CancelExecution(key);
    }

    private static OpenCodeSessionInfo ToSessionInfo(OpenCodeSessionRecord r) => new()
    {
        Id = r.Id,
        ProjectName = r.ProjectName,
        ProjectPath = r.ProjectPath,
        NodeId = r.NodeId,
        Placement = r.Placement,
        ScratchDirectory = r.ScratchDirectory,
        Status = r.Status,
        StopReason = r.StopReason,
        StoppedAt = r.StoppedAt,
        StartedAt = r.StartedAt,
        Model = r.Model,
        Title = r.Title,
        MessageCount = r.MessageCount,
        CostUsd = r.CostUsd,
        InputTokens = r.InputTokens,
        PromptCache = r.PromptCache,
        OutputTokens = r.OutputTokens,
        JobId = r.JobId,
        OpenCodeSessionId = r.OpenCodeSessionId,
        Effort = r.Effort,
        InferenceModels = ReadInferenceModels(r.InferenceModelsJson),
        InferenceSettingsPinned = r.InferenceSettingsPinned,
        QualityTier = r.QualityTier,
        ProviderEntity = r.ProviderEntity,
        Source = r.Source,
        DeveloperInstructions = r.DeveloperInstructions,
        AccessLevel = r.AccessLevel,
        MaxAccessLevel = r.MaxAccessLevel,
        AccessLevelBeforePlan = r.AccessLevelBeforePlan,
        Unattended = r.Unattended,
        AccessLevelSource = r.AccessLevelSource,
    };

    /// <summary>
    /// The launch's developer instructions plus, below full, the access note: an ACP rejection
    /// carries no message to the model, so the reason and where a person changes the level are
    /// given up front. Applied on every spawn, so it names the level the process launches at.
    /// </summary>
    internal static string? WithAccessNote(OpenCodeSessionInfo info, string? developerInstructions)
        => info.AccessLevel is { } level && SessionAccessLevels.IsKnown(level) && level != SessionAccessLevels.Full
            ? SessionAccessNotices.WithLaunchNote(developerInstructions, SessionAccessNotices.LaunchNote(level, info.Unattended))
            : developerInstructions;

    /// <summary>
    /// OpenCode merges this JSON over every config file it loads (global, project, a caller's
    /// <c>OPENCODE_CONFIG_DIR</c> or <c>OPENCODE_CONFIG_CONTENT</c>), so it is the one place a level
    /// can be enforced. OpenCode's own default allows everything, which made Ask close to Full.
    /// </summary>
    internal const string PermissionEnvironment = "OPENCODE_PERMISSION";

    /// <summary>
    /// The ACP session's MCP servers: only RedLeaf's gateway, as <c>leaf</c> over streamable HTTP, when the
    /// launch holds a suite token, else none. ACP headers take literal values, so the token goes in this
    /// stdio request, never on a command line or in OpenCode's config; native servers stay suppressed.
    /// </summary>
    internal static object[] BuildSessionMcpServers(IReadOnlyDictionary<string, string> environment)
        => LeafMcpGateway.UrlFor(environment) is { } url && LeafMcpGateway.TokenFor(environment) is { } token
            ?
            [
                new
                {
                    type = "http",
                    name = LeafMcpGateway.ServerName,
                    url,
                    headers = new[] { new { name = "Authorization", value = "Bearer " + token } },
                },
            ]
            : [];

    private async Task SuppressInheritedMcpAsync(HostSpawnSpec spec, IDictionary<string, string> environment)
    {
        // ACP mcpServers adds to OpenCode's user and project servers. Disable those entries
        // before launching ACP, keeping the provider profile and all other OpenCode config.
        var inheritedServers = await ReadEnabledMcpServers(spec);
        if (inheritedServers.Length == 0) return;

        var config = ReadInlineConfig(_host, environment);
        DisableMcpServers(config, inheritedServers);
        environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
        if ((await ReadEnabledMcpServers(spec)).Length != 0)
            throw new InvalidOperationException("OpenCode configuration still enables inherited MCP servers.");
    }

    internal static void DisableMcpServers(JsonObject config, IEnumerable<string> serverNames)
    {
        if (config["mcp"] is not JsonObject servers)
            config["mcp"] = servers = new JsonObject();
        foreach (var name in serverNames)
        {
            if (servers[name] is not JsonObject server)
                servers[name] = server = new JsonObject();
            server["enabled"] = false;
        }
    }

    private async Task<string[]> ResolveEnabledMcpServersAsync(HostSpawnSpec spec)
    {
        // The CLI resolves the native layers for this exact cwd and environment. Read only
        // the server names, since the resolved config can contain provider secrets.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = _host.Processes.Start(spec with { ArgumentList = ["debug", "config", "--pure"] })
            ?? throw new InvalidOperationException("Could not read OpenCode configuration.");
        try
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Could not read OpenCode configuration.");

            using var resolved = JsonDocument.Parse(await stdout);
            var config = resolved.RootElement;
            if (!config.TryGetProperty("mcp", out var servers) || servers.ValueKind == JsonValueKind.Null)
                return [];
            return servers.EnumerateObject()
                .Where(server => !server.Value.TryGetProperty("enabled", out var enabled)
                    || enabled.ValueKind != JsonValueKind.False)
                .Select(server => server.Name).ToArray();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("OpenCode did not report valid configuration.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>
    /// A persistent session asks for what Ask guards (commands, the network, files outside the
    /// project); edits inside it run, as with Claude at Ask. Set at every level: at Full RedCompute
    /// answers each request_permission with allow_once, so a live change of level needs no relaunch.
    /// </summary>
    internal const string SessionPermissionOverride =
        """{"bash":"ask","webfetch":"ask","websearch":"ask","external_directory":"ask"}""";

    /// <summary>
    /// A one-shot below Full runs with <c>--auto</c> (nobody can answer), which approves anything
    /// not explicitly denied, so what Ask guards is denied outright: file tools in the project only,
    /// like a Claude one-shot at Ask.
    /// </summary>
    internal const string OneshotPermissionOverride =
        """{"bash":"deny","webfetch":"deny","websearch":"deny","external_directory":"deny"}""";

    /// <summary>
    /// Writes the instructions where OpenCode reads them, on the host
    /// (<c>&lt;ComputeDataRoot&gt;/plugins/opencode/instructions/&lt;session&gt;.md</c>, by default under <c>%LOCALAPPDATA%/RedCompute</c>), and names the
    /// file first in <c>OPENCODE_CONFIG_CONTENT</c>, merged over the value the launch would otherwise
    /// carry: one already set in <paramref name="environment"/>, else the one inherited from the host.
    /// </summary>
    internal static void ApplyDeveloperInstructions(IExecutionHost host, IDictionary<string, string> environment,
        string sessionId, string? developerInstructions)
    {
        if (string.IsNullOrWhiteSpace(developerInstructions)) return;

        var directory = host.PathRules.Combine(
            host.Platform.ComputeDataRoot, "plugins", "opencode", "instructions");
        host.Files.CreateDirectory(host.Path(directory));
        var path = host.PathRules.Combine(directory, $"{sessionId}.md");
        host.Files.WriteAllText(host.Path(path), developerInstructions, new UTF8Encoding(false));

        var config = ReadInlineConfig(host, environment);

        var instructions = config["instructions"] as JsonArray ?? new JsonArray();
        instructions.Insert(0, path);
        config["instructions"] = instructions;
        environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
    }

    internal static JsonObject ReadInlineConfig(IExecutionHost host, IDictionary<string, string> environment)
    {
        var existing = environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var set)
            ? set
            : host.Platform.GetEnvironmentVariable("OPENCODE_CONFIG_CONTENT");
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try { return JsonNode.Parse(existing) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { }
        }
        return new JsonObject();
    }

    /// <summary>The CLI on the host: <see cref="CliLocators.OpenCode"/> (shared with the node agent).</summary>
    public string? ResolveOpenCodePath() => CliLocators.OpenCode(_host, _config.OpenCodePath);
}
