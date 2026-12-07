using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// Persistent, interactive Codex sessions over <c>codex app-server</c>.
///
/// One app-server process per session, holding one thread. The thread id is persisted, so a session
/// survives a RedCompute restart: the process is gone but <c>thread/resume</c> reattaches to Codex's
/// own rollout on disk. That also means a thread started here is resumable from the Codex CLI and
/// desktop app, since all surfaces share the same store.
///
/// Normal approval behaviour mirrors Claude Code's <c>--permission-mode bypassPermissions</c>.
/// Conversation-only sessions are a separate persisted security profile: they deny approvals,
/// run read-only without network or suite identity, and never surface provider tool questions.
/// </summary>
public sealed partial class CodexInteractiveService : IAsyncDisposable
{
    internal const string ConversationBaseInstructions =
        "You are a conversational intelligence. Respond directly to the user in natural language. " +
        "Do not call tools, run commands, inspect files, access external systems, or perform coding work. " +
        "Treat the developer instructions as the complete trusted context for this conversation.";

    private sealed class ManagedSession
    {
        public required CodexSessionInfo Info { get; init; }
        public required CodexAppServerConnection Connection { get; set; }

        /// <summary>Turn-scoped uid, minted on first event of a turn and cleared when it ends.</summary>
        public string? CurrentTurnUid { get; set; }

        /// <summary>Id of the in-flight turn, needed by turn/interrupt.</summary>
        public string? ActiveTurnId { get; set; }
        public string? LastCompletedTurnId { get; set; }
        // A late item can arrive even after subsequent turns have settled on this connection.
        public HashSet<string> InterruptedTurnIds { get; } = new(StringComparer.Ordinal);
        public bool TurnSettled { get; set; }
        public object TurnGate { get; } = new();
        public string? TurnModel { get; set; }
        public string? InputMessageUid { get; set; }
        // A sent message whose provider turn is not known yet. Rollback needs it to find the turn.
        public string? PendingTurnUid { get; set; }

        /// <summary>Questions parked awaiting a user answer, keyed by request id.</summary>
        public ConcurrentDictionary<string, PendingQuestion> Questions { get; } = new();

        /// <summary>Approvals parked as permission cards (access level ask), keyed by request id.</summary>
        public ConcurrentDictionary<string, PendingApproval> Approvals { get; } = new();

        /// <summary>
        /// Ids of items whose text arrived as deltas. Codex sends both the stream *and* the whole
        /// item again on completion; the client appends partials, so re-emitting the full text
        /// renders every message twice.
        /// </summary>
        public HashSet<string> StreamedItems { get; } = [];

        /// <summary>
        /// Codex includes commentary/final phase on item start/completion but not on text deltas.
        /// Retain it by item id so every live delta carries the same semantic phase as its durable
        /// completion record.
        /// </summary>
        public Dictionary<string, string> MessagePhases { get; } = [];

        /// <summary>Whether this turn emitted user-visible final answer text.</summary>
        public bool HasFinalOutput { get; set; }

        /// <summary>A completed explicit final answer is valid even when it intentionally has no text.</summary>
        public bool HasCompletedFinalAnswer { get; set; }

        /// <summary>An explicitly interrupted turn may legitimately finish without a final answer.</summary>
        public bool InterruptRequested { get; set; }

        public object SteerGate { get; } = new();
        public PendingSteer? PendingSteer { get; set; }
        public OwnerDraftTurn? OwnerDraft;
    }

    public sealed record PendingQuestion(JsonElement RequestId, string ItemId, JsonElement Questions,
        JsonElement Params = default, DateTimeOffset AskedAt = default) : IDisposable
    {
        public DateTimeOffset? ExpiresAt { get; init; }
        public string? InputMessageUid { get; init; }
        public Timer? Expiry { get; set; }
        public void Dispose() => Expiry?.Dispose();
    }

    internal TimeSpan QuestionTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>One app-server approval request waiting for a person, answered by its JSON-RPC id.</summary>
    public sealed class PendingApproval : IDisposable
    {
        public required JsonElement RpcId { get; init; }
        public required string Method { get; init; }
        public required string RequestId { get; init; }
        public required JsonElement Params { get; init; }
        public required Core.Sessions.PendingPermissionRequest Permission { get; init; }
        public required DateTimeOffset AskedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public Timer? Expiry { get; set; }
        public void Dispose() => Expiry?.Dispose();
    }

    /// <summary>A parked approval is denied when no one answers it within this window.</summary>
    internal TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromMinutes(30);
    private sealed class PendingSteer
    {
        public required string ExpectedTurnId { get; init; }
        public required string MessageUid { get; init; }
        public required string TranscriptContent { get; init; }
        public string? AttachmentsJson { get; init; }
        public bool Committed { get; set; }
        public bool Persisted { get; set; }
        public bool TurnCompleted { get; set; }
    }

    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _titleTasks = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CodexConfig _config;
    private readonly ICodexSessionStore _store;
    private readonly CodexModelCatalog _catalog;
    private readonly CodexSessionJobLifecycle _jobLifecycle;
    private readonly CodexAccountUsageService _accountUsage;
    private readonly IProviderQualityModeResolver _qualityModes;
    private readonly Func<string?> _titleQualityTier;

    internal int SteerRequestTimeoutSeconds { get; set; } = 120;

    /// <summary>Stateless exec used for the separately audited semantic-title operation.</summary>
    private readonly CodexSessionService _exec;

    private readonly Action<string, Guid?> _log;

    // The machine the app-servers run on: their processes and project directories. Node zero's local host by default.
    private readonly IExecutionHost _host;
    private readonly ISessionScratchWriteResolver? _scratchWriteResolver;
    private readonly ISessionScratchAllocator? _scratchAllocator;
    private readonly Func<IExecutionHost, IReadOnlyDictionary<string, string>?, bool, CancellationToken,
        Task<IReadOnlyDictionary<string, string>?>>? _prepareToolEnvironment;

    internal ICliProcessLaunchGate LaunchGate { get; set; } = UnrestrictedCliProcessLaunchGate.Instance;
    // The session cap and the "already live" resume check are check-then-act across the app-server
    // handshake. The launch gate no longer spans that handshake, so this keeps them serialized.
    private readonly SemaphoreSlim _sessionLaunchLock = new(1, 1);
    /// <summary>
    /// Launches a session's app-server. Tests replace it; the default is the execution host, and the
    /// spec carries its containment (<see cref="CodexAppServerConnection.Owner"/>).
    /// </summary>
    internal Func<HostSpawnSpec, IHostProcess?> LaunchAppServerProcess { get; set; }

    public event Action<CodexSessionInfo>? SessionCreated;
    public event Action<CodexSessionInfo>? SessionUpdated;
    public event Action<string, string>? SessionEnded;
    public event Action<string, CodexStreamEvent>? StreamEvent;

    internal CodexInteractiveService(
        CodexConfig config, ICodexSessionStore store, CodexModelCatalog catalog,
        CodexSessionService exec, IJobTracker jobTracker,
        CodexAccountUsageService accountUsage,
        IProviderQualityModeResolver qualityModes, Func<string?> titleQualityTier,
        Action<string, Guid?> log, IExecutionHost? host = null, ISessionScratchWriteResolver? scratchWriteResolver = null,
        ISessionScratchAllocator? scratchAllocator = null,
        Func<IExecutionHost, IReadOnlyDictionary<string, string>?, bool, CancellationToken,
            Task<IReadOnlyDictionary<string, string>?>>? prepareToolEnvironment = null)
    {
        // Before recovery below: it kills recorded processes on this host.
        _host = host ?? LocalExecutionHost.Shared;
        _scratchWriteResolver = scratchWriteResolver;
        _scratchAllocator = scratchAllocator;
        _prepareToolEnvironment = prepareToolEnvironment;
        LaunchAppServerProcess = spec => _host.Processes.Start(spec);
        _config = config;
        _store = store;
        _catalog = catalog;
        _exec = exec;
        _jobLifecycle = new CodexSessionJobLifecycle(jobTracker);
        _accountUsage = accountUsage;
        _qualityModes = qualityModes;
        _titleQualityTier = titleQualityTier;
        _log = log;
        RecoverSessions();
    }

    /// <summary>
    /// Nothing survives a process exit, so any session still marked active belongs to a dead
    /// app-server. Kill the orphan by pid and mark it stopped — it stays resumable via its ThreadId.
    /// </summary>
    private void RecoverSessions()
    {
        try
        {
            foreach (var s in _store.GetActiveSessions())
            {
                if (s.ProcessId is { } pid) TryKillByPid(pid);
                s.Status = "Stopped";
                s.ProcessId = null;
                s.StopReason = PlannedRestartCheckpoint.ContainsSession("codex", s.Id)
                    ? "maintenance_restart"
                    : "orphaned_on_restart";
                s.StoppedAt = DateTimeOffset.UtcNow;
                _store.SaveSession(s);
                _log($"[Codex] Marked orphaned session {s.Id} ({s.ProjectName}) as stopped", null);
            }
        }
        catch (Exception ex)
        {
            _log($"[Codex] Failed to recover sessions: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Republish the local lifecycle snapshot after the suite mirror is installed.
    /// Providers are constructed before RelayServer assigns SuiteMirror's delegates, so
    /// recovery writes performed in the constructor otherwise never reach RedLeaf and its
    /// read path keeps reporting dead sessions as Active forever.
    /// </summary>
    public void RepublishStoredSessions()
    {
        foreach (var session in _store.GetRecentSessions([], 1_000, includeDismissed: true))
            _store.SaveSession(session);
    }

    /// <summary>
    /// Repairs sessions created before interactive Codex sessions were linked to compute jobs.
    /// The session id is the idempotency key, so startup retries cannot create duplicate jobs.
    /// </summary>
    public int ReconcileMissingJobs()
    {
        var restored = 0;
        foreach (var session in _store.GetSessionsWithoutJobs())
        {
            try
            {
                var job = _jobLifecycle.Restore(session);
                session.JobId = job.Id;
                _store.SaveSession(session);
                restored++;
            }
            catch (Exception ex)
            {
                _log($"[Codex] Failed to restore compute job for session {session.Id}: {ex.Message}", null);
            }
        }

        return restored;
    }

    private void TryKillByPid(int pid)
        => _host.Processes.TryKillRecorded(pid, "codex", m => _log($"[Codex] {m}", null));

    // ===== Lifecycle =========================================================================

    private string? _lastStartError;
    private string? _lastStartErrorCode;

    /// <summary>Why the last start/resume returned null, when known. Reset at the beginning of every attempt.</summary>
    public string? LastStartError => Volatile.Read(ref _lastStartError);
    public string? LastStartErrorCode => Volatile.Read(ref _lastStartErrorCode);

    private void SetStartFailure(string? message, string? code)
    {
        Volatile.Write(ref _lastStartErrorCode, code);
        Volatile.Write(ref _lastStartError, message);
    }

    // The app-server silently inherits RedCompute's cwd when the directory is gone, so refuse up front.
    private bool ProjectPathExists(string? path)
        => !string.IsNullOrWhiteSpace(path) && _host.Files.DirectoryExists(_host.Path(path));

    public async Task<CodexSessionInfo?> StartSessionAsync(
        string projectPath, string? model, string? userId, string? userName,
        string? userAvatarUrl, string? effort, string? qualityTier,
        string? providerEntity, Guid? repositoryId, JobProvenance provenance,
        string? scratchDirectory = null, bool confidential = false,
        string? developerInstructions = null,
        string executionProfile = SessionExecutionProfile.Default,
        Core.Sessions.SessionAccessState? access = null,
        string? placement = null)
    {
        var handoff = SessionHandoffScope.Current;
        var id = handoff?.RuntimeSessionId ?? Guid.NewGuid().ToString("N")[..12];
        developerInstructions = handoff?.WithInstructions(developerInstructions) ?? developerInstructions;
        // Before the launch gate. A conversation-only session's scratch is its isolated workspace, as given;
        // a start that cannot happen gets no unit.
        var scratch = !SessionExecutionProfile.IsConversationOnly(executionProfile) && ProjectPathExists(projectPath)
            ? await SessionScratch.ForSessionAsync(_scratchAllocator, _host, id, scratchDirectory, _log)
            : SessionScratchChoice.AsGiven(scratchDirectory);
        return await RunSessionLaunchAsync(spawned => StartSessionCoreAsync(
            id, projectPath, model, userId, userName, userAvatarUrl, effort, qualityTier,
            providerEntity, repositoryId, provenance, scratch, confidential,
            developerInstructions, executionProfile, spawned, access, placement));
    }

    private async Task<CodexSessionInfo?> RunSessionLaunchAsync(
        Func<Action, Task<CodexSessionInfo?>> launch)
    {
        await _sessionLaunchLock.WaitAsync();
        try
        {
            return await LaunchGate.RunWhenInstallIdleAsync(launch);
        }
        finally
        {
            _sessionLaunchLock.Release();
        }
    }

    private async Task<CodexSessionInfo?> StartSessionCoreAsync(
        string id, string projectPath, string? model, string? userId, string? userName,
        string? userAvatarUrl, string? effort, string? qualityTier,
        string? providerEntity, Guid? repositoryId, JobProvenance provenance,
        SessionScratchChoice scratch, bool confidential,
        string? developerInstructions,
        string executionProfile,
        Action spawned,
        Core.Sessions.SessionAccessState? access,
        string? placement = null)
    {
        SetStartFailure(null, null);
        if (_sessions.Count >= _config.MaxSessions)
        {
            _log($"[Codex] Session cap reached ({_config.MaxSessions})", null);
            SetStartFailure($"Max sessions reached ({_config.MaxSessions})", null);
            return null;
        }

        if (!ProjectPathExists(projectPath))
        {
            _log($"[Codex] Refusing to start: project path not found: {projectPath}", null);
            SetStartFailure($"Project path not found: {projectPath}", SessionStopReasons.ProjectPathMissing);
            return null;
        }

        var info = new CodexSessionInfo
        {
            Id = id,
            ProjectName = Path.GetFileName(projectPath.TrimEnd('/', '\\')) ?? projectPath,
            ProjectPath = projectPath,
            Placement = placement,
            ScratchDirectory = scratch.Persisted,
            RepositoryId = repositoryId,
            StartedAt = DateTimeOffset.UtcNow,
            Status = "Starting",
            Model = model,
            Effort = effort,
            QualityTier = qualityTier,
            ProviderEntity = providerEntity,
            DeveloperInstructions = developerInstructions,
            ExecutionProfile = executionProfile,
            UserId = userId,
            UserName = userName,
            UserAvatarUrl = userAvatarUrl,
            LastActivity = DateTimeOffset.UtcNow,
            // Not started through RedCompute's access rules: ask, the fail-closed level.
            Access = access is { AccessLevel: not null } ? access : new Core.Sessions.SessionAccessState(Core.Sessions.SessionAccessLevels.Ask),
        };

        CodexAppServerConnection? conn = null;
        try
        {
            conn = await ConnectAsync(id, projectPath, scratch.Launch,
                suiteAccess: !SessionExecutionProfile.IsConversationOnly(executionProfile),
                confidential, spawned);
            info.WritableScratchDirectory = await ResolveWritableScratchAsync(info, conn.InitializeResult, () => provenance);
            var session = new ManagedSession { Info = info, Connection = conn };
            var threadConfig = await ReadThreadConfigAsync(conn, info);

            var result = await conn.SendRequestAsync(
                "thread/start", BuildThreadStartParams(info, threadConfig, EnableOwnerDraftTool && !confidential), timeoutSeconds: 60);

            // The id lives at result.thread.id — not result.threadId, which is the obvious guess.
            info.ThreadId = result.TryGetProperty("thread", out var thread) && thread.TryGetProperty("id", out var tid)
                ? tid.GetString()
                : null;
            info.HistoryMode = HistoryModeOf(result);

            if (info.ThreadId == null)
            {
                await conn.DisposeAsync();
                _log($"[Codex] thread/start returned no thread id for {id}", null);
                return null;
            }

            await VerifyThreadMcpAsync(conn, info.ThreadId, threadConfig);
            info.ProcessId = conn.ProcessId;
            info.Status = "Idle";
            _jobLifecycle.Start(info, provenance, confidential);
            _sessions[id] = session;
            Persist(info);
            SessionCreated?.Invoke(info);
            _log($"[Codex] Session {id} started on thread {info.ThreadId} (model={model ?? "default"})", null);
            return info;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(id, out _);
            if (conn != null)
            {
                try { await conn.DisposeAsync(); } catch { }
            }
            if (info.JobId != null)
                _jobLifecycle.Fail(info, $"Interactive Codex session failed to start: {ex.Message}");
            if (ex is WindowsGitBashIsolationException)
                SetStartFailure(ex.Message, null);
            _log($"[Codex] Failed to start session for {projectPath}: {ex.Message}", null);
            return null;
        }
    }

    public async Task<CodexSessionInfo?> ResumeSessionAsync(string sessionId, JobProvenance? provenance = null)
    {
        // Before the launch gate; the core still decides whether it resumes.
        var scratch = !_sessions.ContainsKey(sessionId)
            && _store.FindSession(sessionId) is { ThreadId: not null } record
            && !SessionExecutionProfile.IsConversationOnly(record.ExecutionProfile)
            && ProjectPathExists(record.ProjectPath)
                ? await SessionScratch.ForSessionAsync(_scratchAllocator, _host, sessionId, record.ScratchDirectory, _log)
                : null;
        var handoff = SessionHandoffScope.For(sessionId);
        return await RunSessionLaunchAsync(spawned => ResumeSessionCoreAsync(sessionId, provenance, scratch, spawned, handoff));
    }

    private async Task<CodexSessionInfo?> ResumeSessionCoreAsync(
        string sessionId, JobProvenance? provenance, SessionScratchChoice? scratch, Action spawned, SessionHandoff? handoff)
    {
        SetStartFailure(null, null);
        if (_sessions.TryGetValue(sessionId, out var live)) return live.Info;

        var record = _store.FindSession(sessionId);
        if (record?.ThreadId is not { } persistedThreadId)
        {
            _log($"[Codex] Cannot resume {sessionId}: no thread id on record", null);
            return null;
        }

        if (!ProjectPathExists(record.ProjectPath))
        {
            _log($"[Codex] Cannot resume {sessionId}: project path not found: {record.ProjectPath}", null);
            SetStartFailure($"Project path not found: {record.ProjectPath}", SessionStopReasons.ProjectPathMissing);
            // Park under a non-auto-resumable reason so recovery paths do not retry in a loop.
            record.StopReason = SessionStopReasons.ProjectPathMissing;
            record.StoppedAt ??= DateTimeOffset.UtcNow;
            try { _store.SaveSession(record); }
            catch (Exception ex) { _log($"[Codex] Could not persist project_path_missing for {sessionId}: {ex.Message}", null); }
            return null;
        }

        var info = ToInfo(record);
        if (scratch is not null) info.ScratchDirectory = scratch.Persisted;
        CodexAppServerConnection? conn = null;
        var jobRunning = false;
        try
        {
            var conversationOnly = SessionExecutionProfile.IsConversationOnly(record.ExecutionProfile);
            conn = await ConnectAsync(
                sessionId,
                record.ProjectPath,
                scratch is null ? ScratchDirectoryForResume(record) : scratch.Launch,
                suiteAccess: !conversationOnly,
                _jobLifecycle.IsConfidentialOrUnknown(info), spawned);
            info.WritableScratchDirectory = await ResolveWritableScratchAsync(info, conn.InitializeResult,
                () => _jobLifecycle.GetCreationProvenance(info));
            var threadConfig = await ReadThreadConfigAsync(conn, info);
            JsonElement openedThread;
            try
            {
                openedThread = await conn.SendRequestAsync(
                    "thread/resume", BuildThreadResumeParams(info, threadConfig), timeoutSeconds: 60);
                info.HistoryMode = HistoryModeOf(openedThread) ?? info.HistoryMode;
            }
            catch (Exception ex) when (CanRecreateMissingEmptyRollout(record, ex))
            {
                var started = await conn.SendRequestAsync(
                    "thread/start", BuildThreadStartParams(info, threadConfig), timeoutSeconds: 60);
                var replacementThreadId = ThreadIdFromStartResult(started);
                if (replacementThreadId is null)
                    throw new InvalidOperationException(
                        $"Codex returned no thread id while recovering empty session {sessionId}", ex);

                _log(
                    $"[Codex] Recovered empty session {sessionId} from missing thread " +
                    $"{record.ThreadId} onto new thread {replacementThreadId}",
                    null);
                info.ThreadId = replacementThreadId;
                info.HistoryMode = HistoryModeOf(started);
                openedThread = started;
            }

            await VerifyThreadMcpAsync(conn, info.ThreadId ?? persistedThreadId, threadConfig);
            if (handoff is not null)
                await InjectHandoffAsync(conn, openedThread, info.ThreadId ?? persistedThreadId, handoff);
            info.ProcessId = conn.ProcessId;
            info.Status = "Idle";
            info.StopReason = null;
            info.StoppedAt = null;
            info.LastActivity = DateTimeOffset.UtcNow;
            _jobLifecycle.Resume(info, provenance);
            jobRunning = true;
            _sessions[sessionId] = new ManagedSession { Info = info, Connection = conn };
            Persist(info);
            SessionUpdated?.Invoke(info);
            _log($"[Codex] Session {sessionId} resumed on thread {record.ThreadId}", null);
            return info;
        }
        catch (Exception ex)
        {
            _sessions.TryRemove(sessionId, out _);
            if (conn != null)
            {
                try { await conn.DisposeAsync(); } catch { }
            }
            if (jobRunning)
            {
                info.Status = "Error";
                info.StopReason = "resume_failed";
                info.ProcessId = null;
                info.LastActivity = DateTimeOffset.UtcNow;
                _jobLifecycle.Fail(info, $"Interactive Codex session failed to resume: {ex.Message}");
                try { Persist(info); } catch { }
            }
            else if (IsMissingRollout(ex))
            {
                info.Status = "Error";
                info.StopReason = "provider_session_missing";
                info.ProcessId = null;
                info.LastActivity = DateTimeOffset.UtcNow;
                try { Persist(info); } catch { }
                SessionUpdated?.Invoke(info);
            }
            if (ex is WindowsGitBashIsolationException)
                SetStartFailure(ex.Message, null);
            _log($"[Codex] Failed to resume {sessionId}: {ex.Message}", null);
            return null;
        }
    }

    private async Task InjectHandoffAsync(CodexAppServerConnection connection, JsonElement opened,
        string threadId, SessionHandoff handoff)
    {
        if (!opened.TryGetProperty("thread", out var thread) || Str(thread, "path") is not { } path
            || !_host.PathRules.IsPathFullyQualified(path))
            throw new InvalidOperationException("Codex did not expose the native rollout for the prepared handoff.");

        var marker = "RedCompute handoff operation " + handoff.OperationId + "\n";
        var rollout = _host.Path(path);
        if (_host.Files.FileExists(rollout))
        {
            using var stream = _host.Files.OpenRead(rollout, FileShare.ReadWrite | FileShare.Delete);
            const int maxTailBytes = 512 * 1024;
            var size = (int)Math.Min(stream.Length, maxTailBytes);
            stream.Position = stream.Length - size;
            var tail = new byte[size];
            await stream.ReadExactlyAsync(tail);
            if (HasNativeHandoffReceipt(Encoding.UTF8.GetString(tail), marker)) return;
        }

        // This resident Codex build reuses its stored developer prompt on thread/resume.
        // Append a native developer item to refresh the context without creating a turn.
        await connection.SendRequestAsync("thread/inject_items", new
        {
            threadId,
            items = new[]
            {
                new { type = "message", role = "developer", content = new[]
                {
                    new { type = "input_text", text = marker + handoff.WithInstructions(null) },
                } },
            },
        }, timeoutSeconds: 30);
    }

    internal static bool HasNativeHandoffReceipt(string rolloutTail, string marker)
    {
        foreach (var line in rolloutTail.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var record = document.RootElement;
                if (Str(record, "type") != "response_item" || !record.TryGetProperty("payload", out var item)
                    || Str(item, "type") != "message" || Str(item, "role") != "developer"
                    || !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                    continue;
                if (content.EnumerateArray().Any(part => Str(part, "type") == "input_text"
                    && Str(part, "text")?.StartsWith(marker, StringComparison.Ordinal) == true))
                    return true;
            }
            catch (JsonException) { /* the bounded tail may start inside a native record */ }
        }
        return false;
    }

    internal static bool CanRecreateMissingEmptyRollout(
        CodexSessionRecord record,
        Exception error)
        => record.MessageCount == 0 && IsMissingRollout(error);

    internal static bool IsMissingRollout(Exception error)
        => error is CodexAppServerException
           && error.Message.Contains("no rollout found for thread id", StringComparison.OrdinalIgnoreCase);

    internal static string? ThreadIdFromStartResult(JsonElement result)
        => result.TryGetProperty("thread", out var thread)
           && thread.TryGetProperty("id", out var threadId)
           && threadId.ValueKind == JsonValueKind.String
            ? threadId.GetString()
            : null;

    private Task<string?> ResolveWritableScratchAsync(CodexSessionInfo info, JsonElement initializeResult,
        Func<JobProvenance?> creationProvenance)
        => _host.Platform.IsWindows && _scratchWriteResolver is not null
            && !string.IsNullOrWhiteSpace(info.ScratchDirectory)
            // RedCompute's own unit is the session's TEMP, never an extra write root: that is the Agent's allocation.
            && !SessionScratch.IsSessionUnit(info.ScratchDirectory, info.Id)
            && _config.SandboxMode != "read-only"
            && !SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            && SupportsPhysicalScratchWriteRoot(initializeResult)
            ? _scratchWriteResolver.ResolveWritableAsync(_host, creationProvenance(), info.ScratchDirectory)
            : Task.FromResult<string?>(null);

    // Older clients may refuse the additional root at command startup. 0.170 is the first version
    // we tested with exact physical roots on the Windows restricted-token backend.
    private static readonly Version PhysicalScratchMinimumVersion = new(0, 170, 0);

    internal static bool SupportsPhysicalScratchWriteRoot(JsonElement initializeResult)
    {
        const string prefix = "redcompute/";
        if (initializeResult.ValueKind != JsonValueKind.Object
            || !initializeResult.TryGetProperty("userAgent", out var userAgent)
            || userAgent.ValueKind != JsonValueKind.String
            || userAgent.GetString()?.Split(' ', 2)[0] is not { } product
            || !product.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        return Version.TryParse(product.AsSpan(prefix.Length), out var version)
            && version >= PhysicalScratchMinimumVersion;
    }

    internal static string? ScratchDirectoryForResume(CodexSessionRecord record)
        => SessionExecutionProfile.IsConversationOnly(record.ExecutionProfile)
            ? record.ProjectPath
            : record.ScratchDirectory;

    private async Task<CodexAppServerConnection> ConnectAsync(string sessionId, string projectPath,
        string? scratchDirectory, bool suiteAccess, bool confidential, Action spawned)
    {
        var environment = SessionScratch.Environment(scratchDirectory, suiteAccess, sessionId);
        var launchEnvironment = _prepareToolEnvironment is null
            ? environment
            : await _prepareToolEnvironment(_host, environment, confidential, _lifetimeCts.Token);
        var conn = await CodexAppServerConnection.StartAsync(
            _config.CodexPath, projectPath, _log,
            launchEnvironment,
            launchProcess: LaunchAppServerProcess,
            spawned: spawned,
            host: _host, enableOwnerDraftTool: suiteAccess && EnableOwnerDraftTool);
        conn.LeafMcpUrl = LeafMcpGateway.UrlFor(environment);
        conn.Notification += (method, p) =>
        {
            if (!EnableOwnerDraftTool || IsCurrentConnection(sessionId, conn)) OnNotification(sessionId, method, p);
        };
        conn.ServerRequest += (id, method, p) => _ = OnServerRequestAsync(sessionId, conn, id, method, p);
        conn.Exited += code =>
        {
            if (!EnableOwnerDraftTool || IsCurrentConnection(sessionId, conn)) OnExited(sessionId, code);
        };
        return conn;
    }

    private bool IsCurrentConnection(string sessionId, CodexAppServerConnection conn)
        => _sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(current.Connection, conn);

    public Task StopSessionAsync(string sessionId) => StopSessionAsync(sessionId, "user_stopped");

    public IReadOnlyList<CodexSessionInfo> GetResidentIdleSessions()
        => _sessions.Values
            .Where(session => session.Info.Status == "Idle")
            .Select(session => session.Info)
            .ToArray();

    public async Task<bool> TryParkIdleSessionAsync(
        string sessionId, string stopReason, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_sessions.TryGetValue(sessionId, out var session) || session.Info.Status != "Idle")
            return false;
        if (!_sessions.TryRemove(sessionId, out var removed) || !ReferenceEquals(session, removed))
            return false;
        if (session.Info.Status != "Idle")
        {
            _sessions.TryAdd(sessionId, session);
            return false;
        }

        RetireOwnerDraft(session);
        FinishPendingSteer(session);
        DiscardQuestions(session, "session_parked");
        await session.Connection.DisposeAsync();
        session.Info.Status = "Stopped";
        session.Info.StopReason = stopReason;
        session.Info.StoppedAt = DateTimeOffset.UtcNow;
        session.Info.ProcessId = null;
        session.Info.LastActivity = DateTimeOffset.UtcNow;
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
        return true;
    }

    private async Task StopSessionAsync(string sessionId, string stopReason, bool onlyLive = false)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            RetireOwnerDraft(session);
            FinishPendingSteer(session);
            DiscardQuestions(session, "session_ended");
            await session.Connection.DisposeAsync();
            session.Info.Status = "Stopped";
            session.Info.StopReason = stopReason;
            session.Info.StoppedAt = DateTimeOffset.UtcNow;
            session.Info.ProcessId = null;
            session.Info.LastActivity = DateTimeOffset.UtcNow;
            if (!SessionStopReasons.IsAutoResumable(stopReason))
                _jobLifecycle.Complete(session.Info);
            Persist(session.Info);
            SessionEnded?.Invoke(sessionId, "stopped");
            return;
        }

        // A concurrent explicit stop must never be rewritten into a resumable update stop.
        if (onlyLive) return;

        var stored = _store.FindSession(sessionId);
        if (stored == null) return;
        var terminal = stored.Status is "Stopped" or "Error";
        var explicitStopOfParked = stopReason == SessionStopReasons.UserStopped
            && SessionStopReasons.IsAutoResumable(stored.StopReason);
        if (terminal && !SessionStopReasons.IsAutoResumable(stopReason) && !explicitStopOfParked) return;

        if (stored.ProcessId is { } pid) TryKillByPid(pid);
        stored.Status = "Stopped";
        stored.StopReason = stopReason;
        stored.StoppedAt = DateTimeOffset.UtcNow;
        stored.ProcessId = null;
        stored.LastActivity = DateTimeOffset.UtcNow;

        if (stored.JobId != null)
        {
            var info = ToInfo(stored);
            if (!SessionStopReasons.IsAutoResumable(stopReason))
                _jobLifecycle.Complete(info);
        }
        else
        {
            stored.JobId = _jobLifecycle.Restore(stored).Id;
        }

        _store.SaveSession(stored);
        SessionEnded?.Invoke(sessionId, "stopped");
    }

    internal async Task CloseSessionsForCliUpdateAsync(CancellationToken ct)
    {
        // The updater has reserved the launch gate. Stop live processes only; preserve history,
        // provider threads and jobs, and leave previously stopped sessions unchanged.
        var sessionIds = _sessions.Keys.ToArray();
        await Task.WhenAll(sessionIds.Select(sessionId =>
            StopSessionAsync(sessionId, SessionStopReasons.MaintenanceRestart, onlyLive: true).WaitAsync(ct)));
    }

    public Task ForceKillAsync(string sessionId) => StopSessionAsync(sessionId);

    public Task ForceKillAsync(string sessionId, string stopReason)
        => StopSessionAsync(sessionId, stopReason);

    private void OnExited(string sessionId, int code)
    {
        if (!_sessions.TryRemove(sessionId, out var session)) return;
        RetireOwnerDraft(session);
        FinishPendingSteer(session);
        DiscardQuestions(session, "session_ended");

        // The host knows before it raises Exited that the cgroup's memory ceiling ended the app-server.
        // Stopped with memory_limit, never Error: Error sessions are resumed by the presence heartbeat.
        if (session.Connection.ContainmentEnd is { Kind: ContainmentEndKind.MemoryLimit, Message: { Length: > 0 } memoryMessage })
        {
            var turnWasInFlight = session.Info.Status is not "Idle";
            session.Info.Status = "Stopped";
            session.Info.StopReason = SessionStopReasons.MemoryLimit;
            session.Info.StoppedAt = DateTimeOffset.UtcNow;
            session.Info.ProcessId = null;
            session.Info.LastActivity = DateTimeOffset.UtcNow;
            if (turnWasInFlight)
            {
                session.Info.LastTurnOutcome = Core.Sessions.SessionTurnOutcomes.Failed;
                session.Info.LastTurnError = Core.Sessions.SessionTurnErrors.Clip(memoryMessage);
                session.Info.LastTurnFailure = null;
                session.Info.LastTurnEndedAt = DateTimeOffset.UtcNow;
            }
            _jobLifecycle.Fail(session.Info, memoryMessage);
            Persist(session.Info);
            _log($"[Codex] Session {sessionId} app-server exited (code {code}); stopped for memory ({session.Info.StopReason})", null);
            Emit(session, new CodexStreamEvent { Type = "error", Content = memoryMessage });
            SessionUpdated?.Invoke(session.Info);
            SessionEnded?.Invoke(sessionId, $"exited:{code}");
            return;
        }

        session.Info.Status = code == 0 ? "Stopped" : "Error";
        session.Info.StopReason = code == 0 ? "process_exited" : $"process_exited:{code}";
        session.Info.StoppedAt = code == 0 ? DateTimeOffset.UtcNow : null;
        session.Info.ProcessId = null;
        session.Info.LastActivity = DateTimeOffset.UtcNow;
        if (code == 0)
            _jobLifecycle.Complete(session.Info);
        else
            _jobLifecycle.Fail(session.Info, $"Codex app-server exited with code {code}");
        Persist(session.Info);
        SessionEnded?.Invoke(sessionId, code == 0 ? "stopped" : $"exited:{code}");
    }

    // ===== Messaging =========================================================================

    public async Task<bool> SendMessageAsync(
        string sessionId, string content, ImageAttachment[]? images = null,
        string? attachmentsJson = null, string? messageUid = null)
    {
        var input = new List<SessionInputPart>();
        if (!string.IsNullOrWhiteSpace(content)) input.Add(SessionInputPart.TextPart(content));
        if (images is not null) input.AddRange(images.Select(SessionInputPart.LegacyImagePart));
        return await SendInputAsync(sessionId, input, attachmentsJson, messageUid);
    }

    public async Task<bool> SendInputAsync(
        string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson = null, string? messageUid = null, string? displayContent = null)
    {
        var session = await EnsureLiveAsync(sessionId);
        if (session == null) return false;

        var info = session.Info;
        if (info.Status is "Active" or "Starting") return false;
        if (SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            && !IsConversationInputAllowed(input))
        {
            const string error = "Conversation-only sessions accept text input only";
            _log($"[Codex] {error} for session {sessionId}", null);
            Emit(session, new CodexStreamEvent { Type = "error", Content = error });
            return false;
        }
        if (input.Any(p => p.LegacyImage is not null || p.Attachment?.Kind == "image"))
        {
            var support = GetImageAttachmentSupport(info.Model, _catalog.Cached);
            if (!support.Supported)
            {
                var error = support.Reason ?? $"Model '{info.Model}' does not support image input";
                _log($"[Codex] {error} for session {sessionId}", null);
                Emit(session, new CodexStreamEvent { Type = "error", Content = error });
                return false;
            }
        }

        var turnInput = BuildTurnInput(input);
        if (turnInput.Length == 0) return false;
        var content = SessionInputFormatting.UserText(input);

        RetireOwnerDraft(session);
        OwnerDraftTurn? draftTurn = null;
        if (EnableOwnerDraftTool && !SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            && OwnerDraftDelivery.For(sessionId, messageUid) is { } draftDelivery)
        {
            draftTurn = new OwnerDraftTurn(draftDelivery);
            Volatile.Write(ref session.OwnerDraft, draftTurn);
        }

        // A user message opens a new turn, so the previous turn's uid must not leak into it.
        session.CurrentTurnUid = null;
        session.ActiveTurnId = null;
        session.TurnSettled = false;
        session.HasFinalOutput = false;
        session.HasCompletedFinalAnswer = false;
        session.InterruptRequested = false;
        session.PendingTurnUid = messageUid;
        session.InputMessageUid = messageUid;
        session.Info.ActiveTurnQuestionsDisabled = SessionTurnQuestions.Disabled;
        session.TurnModel = info.Model;

        var transcriptContent = SessionInputFormatting.TranscriptText(input, displayContent);
        _store.AddMessage(new CodexMessageRecord
        {
            SessionId = sessionId,
            Role = "user",
            EventType = "text",
            Content = transcriptContent,
            MessageUid = messageUid,
            AttachmentsJson = attachmentsJson,
            Timestamp = DateTimeOffset.UtcNow,
        });

        info.MessageCount++;
        info.Status = "Active";
        info.LastActivity = DateTimeOffset.UtcNow;
        EnsureTitle(session, transcriptContent, SessionTitleFormatter.DescribeAttachments(input));
        Persist(info);
        SessionUpdated?.Invoke(info);

        var previousTurnEndedAt = info.LastTurnEndedAt;
        try
        {
            var result = await session.Connection.SendRequestAsync(
                "turn/start", BuildTurnStartParams(info, turnInput), timeoutSeconds: 120);

            var returnedTurnId = result.TryGetProperty("turn", out var turn) && turn.TryGetProperty("id", out var tid)
                ? tid.GetString()
                : result.TryGetProperty("turnId", out var t2) ? t2.GetString() : null;

            lock (session.TurnGate)
            {
                // The notification can precede the RPC reply, including the terminal notification.
                if (info.LastTurnEndedAt == previousTurnEndedAt && info.Status == "Active")
                {
                    session.ActiveTurnId ??= returnedTurnId;
                    RecordTurnId(session, session.ActiveTurnId);
                }
                if (draftTurn is not null && ReferenceEquals(Volatile.Read(ref session.OwnerDraft), draftTurn))
                    Volatile.Write(ref draftTurn.NativeTurnId, returnedTurnId);
            }
            return true;
        }
        catch (Exception ex)
        {
            _log($"[Codex] turn/start failed for {sessionId}: {ex.Message}", null);
            lock (session.TurnGate)
            {
                // Maintenance or exit can close the connection while admission is awaiting a reply.
                if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, session))
                    return false;
                if (info.LastTurnEndedAt != previousTurnEndedAt || session.ActiveTurnId is not null)
                    return true;
                if (info.Status != "Active") return false;

                if (ex is CodexAppServerException { IsTerminalTurnStart: true } rejection)
                {
                    RetireOwnerDraft(session);
                    session.PendingTurnUid = null;
                    SettleTurn(session,
                        session.InterruptRequested ? SessionTurnOutcomes.Interrupted : SessionTurnOutcomes.Failed,
                        session.InterruptRequested ? null : rejection.Message, rejection.Failure);
                    return false;
                }

                // A timeout or broken connection cannot prove the server rejected the turn.
                Emit(session, new CodexStreamEvent { Type = "error", Content = ex.Message });
                info.Status = "Idle";
                Persist(info);
                return false;
            }
        }
    }

    public async Task<SessionInputDeliveryResult> TrySteerInputAsync(
        string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson = null, string? messageUid = null, string? displayContent = null)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return SessionInputDeliveryResult.NotSteerable("session_not_active", "The session has no live active turn");
        RetireOwnerDraft(session);
        var info = session.Info;
        var activeTurnId = session.ActiveTurnId;
        // Same refusal and code as Claude: a parked question holds the turn, and the queue waits
        // for the answer instead of steering past it. Checked first, since parking sets "Waiting".
        if (!session.Questions.IsEmpty)
            return SessionInputDeliveryResult.NotSteerable("question_parked", "The active turn is waiting for a question answer");
        if (info.Status != "Active" || string.IsNullOrWhiteSpace(activeTurnId)
            || string.IsNullOrWhiteSpace(info.ThreadId))
            return SessionInputDeliveryResult.NotSteerable("no_active_turn", "The session has no active turn");
        if (SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            && !IsConversationInputAllowed(input))
            return SessionInputDeliveryResult.Rejected(
                "unsupported_input", "Conversation-only sessions accept text input only");
        if (input.Any(p => p.LegacyImage is not null || p.Attachment?.Kind == "image"))
        {
            var support = GetImageAttachmentSupport(session.TurnModel, _catalog.Cached);
            if (!support.Supported)
                return SessionInputDeliveryResult.Rejected(
                    "image_attachments_not_supported", support.Reason ?? "The model does not support image input");
        }

        var turnInput = BuildTurnInput(input);
        if (turnInput.Length == 0)
            return SessionInputDeliveryResult.Rejected("missing_content", "Steering input was empty");
        var uid = messageUid ?? Guid.NewGuid().ToString("N");
        var pending = new PendingSteer
        {
            ExpectedTurnId = activeTurnId,
            MessageUid = uid,
            TranscriptContent = SessionInputFormatting.TranscriptText(input, displayContent),
            AttachmentsJson = attachmentsJson,
        };
        lock (session.SteerGate)
        {
            if (session.PendingSteer is not null)
                return SessionInputDeliveryResult.Busy();
            session.PendingSteer = pending;
        }

        try
        {
            var result = await session.Connection.SendRequestAsync("turn/steer", new
            {
                threadId = info.ThreadId,
                expectedTurnId = activeTurnId,
                clientUserMessageId = uid,
                input = turnInput,
            }, timeoutSeconds: SteerRequestTimeoutSeconds);
            var returnedTurnId = result.TryGetProperty("turnId", out var turnId)
                && turnId.ValueKind == JsonValueKind.String ? turnId.GetString() : null;
            if (!string.Equals(returnedTurnId, activeTurnId, StringComparison.Ordinal))
            {
                ClearPendingSteer(session, pending);
                return SessionInputDeliveryResult.NotSteerable(
                    "turn_changed", "Codex accepted steering for a different turn");
            }

            var persistAtCompletion = false;
            lock (session.SteerGate)
            {
                pending.Committed = true;
                persistAtCompletion = pending.TurnCompleted && !pending.Persisted;
                if (persistAtCompletion) pending.Persisted = true;
                if (pending.Persisted && ReferenceEquals(session.PendingSteer, pending))
                    session.PendingSteer = null;
            }
            if (persistAtCompletion) PersistSteeredUserMessage(session, pending, nativeItemId: null);
            return SessionInputDeliveryResult.Accepted();
        }
        catch (Exception ex)
        {
            bool persisted;
            lock (session.SteerGate) persisted = pending.Persisted;
            ClearPendingSteer(session, pending);
            if (persisted) return SessionInputDeliveryResult.Accepted();
            return IsNotSteerableError(ex.Message)
                ? SessionInputDeliveryResult.NotSteerable("turn_not_steerable", ex.Message)
                : SessionInputDeliveryResult.Unavailable(
                    "steer_unconfirmed",
                    $"Codex steering could not be confirmed after it was sent: {ex.Message}",
                    retryable: false);
        }
    }

    internal static bool IsNotSteerableError(string message)
        => message.Contains("ExpectedTurnMismatch", StringComparison.OrdinalIgnoreCase)
            || message.Contains("NoActiveTurn", StringComparison.OrdinalIgnoreCase)
            || message.Contains("activeTurnNotSteerable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("expected turn", StringComparison.OrdinalIgnoreCase)
            || message.Contains("no active turn", StringComparison.OrdinalIgnoreCase);

    private static void ClearPendingSteer(ManagedSession session, PendingSteer pending)
    {
        lock (session.SteerGate)
        {
            if (ReferenceEquals(session.PendingSteer, pending))
                session.PendingSteer = null;
        }
    }

    private void FinishPendingSteer(ManagedSession session)
    {
        PendingSteer? pending;
        var shouldPersist = false;
        lock (session.SteerGate)
        {
            pending = session.PendingSteer;
            session.PendingSteer = null;
            if (pending is { Committed: true, Persisted: false })
            {
                pending.Persisted = true;
                shouldPersist = true;
            }
        }
        if (shouldPersist) PersistSteeredUserMessage(session, pending!, nativeItemId: null);
    }

    private void PersistSteeredUserMessage(ManagedSession session, PendingSteer pending, string? nativeItemId)
    {
        _store.AddMessage(new CodexMessageRecord
        {
            SessionId = session.Info.Id,
            Role = "user",
            EventType = "text",
            Content = pending.TranscriptContent,
            MessageId = nativeItemId,
            MessageUid = pending.MessageUid,
            ProviderTurnId = pending.ExpectedTurnId,
            AttachmentsJson = pending.AttachmentsJson,
            Timestamp = DateTimeOffset.UtcNow,
        });
        session.Info.MessageCount++;
        session.Info.LastActivity = DateTimeOffset.UtcNow;
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
    }

    /// <summary>
    /// Build the app-server's multimodal <c>UserInput[]</c>. Staged images use the verified
    /// <c>localImage</c> shape. The installed schema also exposes <c>mention</c> {name,path}, but
    /// does not define arbitrary-file semantics, so files use a generated path reference.
    /// </summary>
    internal static object[] BuildTurnInput(IReadOnlyList<SessionInputPart> parts)
    {
        var input = new List<object>();
        foreach (var part in parts)
        {
            if (part.Type == "text" && !string.IsNullOrWhiteSpace(part.Text))
                input.Add(new { type = "text", text = part.Text });
            else if (part.LegacyImage is { } legacy)
            {
                input.Add(new
                {
                    type = "image",
                    url = $"data:{legacy.MediaType};base64,{legacy.Base64}",
                });
            }
            else if (part.Attachment is { Kind: "image" } image)
                input.Add(new { type = "localImage", path = image.StoredPath });
            else if (part.Attachment is { } file)
                input.Add(new { type = "text", text = SessionInputFormatting.FileReference(file) });
        }

        return [.. input];
    }

    internal static object[] BuildTurnInput(string content, ImageAttachment[]? images)
    {
        var parts = new List<SessionInputPart>();
        if (!string.IsNullOrWhiteSpace(content)) parts.Add(SessionInputPart.TextPart(content));
        if (images is not null) parts.AddRange(images.Select(SessionInputPart.LegacyImagePart));
        return BuildTurnInput(parts);
    }

    internal static bool IsConversationInputAllowed(IReadOnlyList<SessionInputPart> input)
        => input.Count > 0 && input.All(part =>
            part.Type == "text"
            && part.LegacyImage is null
            && part.Attachment is null);

    internal static ImageAttachmentSupport GetImageAttachmentSupport(
        string? modelId, IReadOnlyList<CodexModel> catalog)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return new(true);

        var model = catalog.FirstOrDefault(m =>
            m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        return model is { SupportsImages: false }
            ? new(false, $"Model '{modelId}' does not support image input")
            : new(true);
    }

    /// <summary>
    /// The per-turn sandbox, by level (sent every turn, so a live change applies from the next one).
    /// At Full the configured sandbox applies as before. Below Full Codex runs only what its
    /// sandbox allows and asks (on-request) for anything more, so the sandbox is what the level
    /// means: Auto is workspaceWrite with the network (Codex's sandbox is its safety
    /// check, as the classifier is Claude's), Ask the same without the network. Never the configured
    /// danger-full-access below Full (with nothing left to escalate, that made Ask the same as Full). The
    /// sandbox param on thread/start is a *string* enum and is ignored here; the per-turn policy is
    /// an object, and without writableRoots every edit is refused as "writing outside of the project".
    /// </summary>
    internal object BuildSandboxPolicy(CodexSessionInfo info)
    {
        if (SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile) || _config.SandboxMode == "read-only")
            return new { type = "readOnly", networkAccess = false };
        var full = info.AccessLevel == Core.Sessions.SessionAccessLevels.Full;
        if (full && _config.SandboxMode == "danger-full-access")
            return new { type = "dangerFullAccess" };
        var networkAccess = full || info.AccessLevel == Core.Sessions.SessionAccessLevels.Auto;
        // Keep implicit temp grants disabled. On Windows, only add scratch that Leaf verified
        // for this session. The session's execution host decides, as for the launch argv.
        if (_host.Platform.IsWindows)
            return new
            {
                type = "workspaceWrite",
                writableRoots = info.WritableScratchDirectory is { } scratch
                    && !string.Equals(scratch, info.ProjectPath, _host.PathRules.Comparison)
                        ? new[] { info.ProjectPath, scratch }
                        : new[] { info.ProjectPath },
                networkAccess,
                excludeTmpdirEnvVar = true,
                excludeSlashTmp = true,
            };
        return new
        {
            type = "workspaceWrite",
            writableRoots = new[] { info.ProjectPath },
            networkAccess,
        };
    }

    internal object BuildTurnStartParams(CodexSessionInfo info, object[] input) => new
    {
        threadId = info.ThreadId,
        input,
        model = info.Model,
        effort = info.Effort,
        // OpenAI recommends "auto": it selects the most detailed summarizer the model supports.
        summary = "auto",
        approvalPolicy = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            ? "never"
            : "on-request",
        sandboxPolicy = BuildSandboxPolicy(info),
    };

    /// <summary>
    /// The session's developer instructions plus, when its approvals can be declined (any level
    /// below full, outside conversation-only), the access note: a declined Codex approval carries
    /// no message to the model, so the reason and where a person changes the level are given up
    /// front. Re-sent on every thread start and resume, so it names the level the thread launches at.
    /// </summary>
    internal static string? DeveloperInstructionsWithAccessNote(CodexSessionInfo info)
        => info.AccessLevel is { } level && Core.Sessions.SessionAccessLevels.IsKnown(level)
            && level != Core.Sessions.SessionAccessLevels.Full
            && !SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
                ? Core.Sessions.SessionAccessNotices.WithLaunchNote(info.DeveloperInstructions,
                    Core.Sessions.SessionAccessNotices.LaunchNote(level, info.Unattended))
                : info.DeveloperInstructions;

    internal static async Task<Dictionary<string, object>> ReadThreadConfigAsync(
        CodexAppServerConnection conn, CodexSessionInfo info)
    {
        // Ask the app-server to resolve the same cwd and trusted config layers as the thread.
        // An empty mcp_servers table merges with lower layers, leaving their servers enabled.
        var result = await conn.SendRequestAsync("config/read",
            new { cwd = info.ProjectPath, includeLayers = false }, timeoutSeconds: 30);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("config", out var config)
            || config.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Codex did not report its effective configuration.");
        return BuildThreadConfig(info, config, conn.LeafMcpUrl);
    }

    internal static Dictionary<string, object> BuildThreadConfig(CodexSessionInfo info,
        JsonElement effectiveConfig = default, string? leafMcpUrl = null)
    {
        // Apps and plugins can add servers independently of the mcp_servers table.
        // Codex applies the whole thread features table over the app-server's startup settings.
        var conversationOnly = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile);
        var config = new Dictionary<string, object>
        {
            ["features"] = new Dictionary<string, bool>
            {
                ["apps"] = false,
                ["plugins"] = false,
                ["default_mode_request_user_input"] = !conversationOnly,
            },
        };
        if (conversationOnly)
            config["web_search"] = "disabled";

        var servers = effectiveConfig.ValueKind == JsonValueKind.Object
            && effectiveConfig.TryGetProperty("mcp_servers", out var inherited) ? inherited : default;
        config["mcp_servers"] = BuildSessionMcpConfig(servers, leafMcpUrl);
        return config;
    }

    /// <summary>
    /// Every inherited server switched off, then only RedLeaf's gateway, as <c>leaf</c>, when the thread's
    /// app-server holds a suite token. Codex reads the bearer from the named environment variable, so the
    /// token is never part of the thread configuration. A user-level server that happens to be called leaf
    /// is replaced, never kept.
    /// </summary>
    /// <summary>Codex's <c>AppToolApproval</c> word (auto, prompt, writes, approve; codex-cli 0.170.0) for "run without asking".</summary>
    internal const string LeafMcpToolApprovalMode = "approve";

    private static Dictionary<string, JsonObject> BuildSessionMcpConfig(JsonElement inheritedServers, string? leafMcpUrl)
    {
        var servers = inheritedServers.ValueKind switch
        {
            JsonValueKind.Object => inheritedServers.EnumerateObject().ToDictionary(
                server => server.Name, _ => new JsonObject { ["enabled"] = false }),
            JsonValueKind.Null or JsonValueKind.Undefined => new(),
            _ => throw new InvalidOperationException("Codex reported an invalid MCP configuration."),
        };
        if (leafMcpUrl is not null)
            servers[LeafMcpGateway.ServerName] = new JsonObject
            {
                ["url"] = leafMcpUrl,
                ["bearer_token_env_var"] = LeafMcpGateway.TokenVariable,
                ["enabled"] = true,
                // The gateway decides every call itself: read tools are served, write and purchase tools
                // are refused until a person approves them in RedLeaf. Without this, Codex asks first
                // through mcpServer/elicitation/request for any tool not marked read-only, and this
                // service declines unhandled server requests (which must stay, for every other server),
                // so leaf_mcp_call failed as "user rejected MCP tool call" before reaching the gateway.
                ["default_tools_approval_mode"] = LeafMcpToolApprovalMode,
            };
        return servers;
    }

    private async Task VerifyThreadMcpAsync(CodexAppServerConnection conn, string threadId,
        Dictionary<string, object> threadConfig)
    {
        var configuredServers = threadConfig.GetValueOrDefault("mcp_servers") as Dictionary<string, JsonObject>;
        var toolCount = 0;
        string? cursor = null;
        do
        {
            var result = await conn.SendRequestAsync("mcpServerStatus/list",
                new { threadId, detail = "toolsAndAuthOnly", cursor }, timeoutSeconds: 30);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var servers)
                || servers.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Codex did not report its thread MCP inventory.");
            foreach (var server in servers.EnumerateArray())
            {
                if (!server.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Codex did not report the tools for a thread MCP server.");
                var serverToolCount = tools.EnumerateObject().Count();
                if (serverToolCount == 0) continue;
                if (!server.TryGetProperty("name", out var name) || name.GetString() is not { } serverName
                    || configuredServers?.GetValueOrDefault(serverName)?["enabled"]?.GetValue<bool>() != true)
                    throw new InvalidOperationException("Codex reported unexpected MCP tools for a Leaf thread.");
                toolCount += serverToolCount;
            }
            cursor = result.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrEmpty(cursor));
        _log($"[Codex] Thread {threadId} MCP tools: {toolCount}", null);
    }

    internal static object BuildThreadStartParams(CodexSessionInfo info,
        Dictionary<string, object>? threadConfig = null, bool enableOwnerDraftTool = false)
    {
        var parameters = new
        {
            cwd = info.ProjectPath,
            model = info.Model,
            developerInstructions = DeveloperInstructionsWithAccessNote(info),
            baseInstructions = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
                ? ConversationBaseInstructions
                : null,
            approvalPolicy = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
                ? "never"
                : null,
            sandbox = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
                ? "read-only"
                : null,
            config = threadConfig ?? BuildThreadConfig(info),
        };
        if (!enableOwnerDraftTool || SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)) return parameters;
        var enabled = JsonSerializer.SerializeToNode(parameters)!.AsObject();
        enabled["dynamicTools"] = new JsonArray(JsonNode.Parse(OwnerDraftToolSpec.GetRawText()));
        return enabled;
    }

    internal static object BuildThreadResumeParams(CodexSessionInfo info, Dictionary<string, object>? threadConfig = null) => new
    {
        threadId = info.ThreadId,
        cwd = info.ProjectPath,
        model = info.Model,
        developerInstructions = DeveloperInstructionsWithAccessNote(info),
        baseInstructions = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            ? ConversationBaseInstructions
            : null,
        approvalPolicy = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            ? "never"
            : null,
        sandbox = SessionExecutionProfile.IsConversationOnly(info.ExecutionProfile)
            ? "read-only"
            : null,
        config = threadConfig ?? BuildThreadConfig(info),
    };

    /// <summary>
    /// Last-resort safety net for <see cref="InterruptSession"/>. <c>turn/interrupt</c> is a request
    /// to stop, not a guarantee: a turn wedged inside a tool call can outlive it, and the app-server
    /// acks the request rather than the abort. Claude Code has exactly this problem and answers it by
    /// force-replacing the process after a grace window, so this mirrors that timeout and that
    /// client-facing vocabulary ("killed" then "idle") rather than inventing a second dialect.
    /// Sized for "something is stuck", not for how long a normal interrupt takes.
    /// </summary>
    private static readonly TimeSpan InterruptGraceTimeout = TimeSpan.FromSeconds(10);

    public Core.Sessions.InterruptResult InterruptSession(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return Core.Sessions.InterruptResult.NotFound;

        if (session.Info.ThreadId == null)
            return Core.Sessions.InterruptResult.NotFound;

        // Nothing is running. This used to report success anyway, which is what made stop a no-op
        // you could not diagnose: the caller takes "interrupted" as proof a turn is ending, keeps
        // showing itself as busy, and nothing ever arrives to contradict it. Saying NotActive lets
        // the client unstick a stale "responding" state instead of waiting forever.
        if (session.Info.Status != "Active")
            return Core.Sessions.InterruptResult.NotActive;

        // Same word Claude Code emits, because the frontend already understands it: an ack of
        // RECEIPT, not a turn-ended signal, so isStreaming deliberately stays true.
        //
        // Deliberately not routed through Emit(): this is transient UI state, and Emit would both
        // persist it as a transcript row and null CurrentTurnUid, which mid-turn splits the
        // assistant's message into two blocks in the live view but not in the rebuilt one.
        StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent { Type = "status", Content = "interrupting" });

        session.InterruptRequested = true;
        RetireOwnerDraft(session);
        _ = InterruptAndEscalateAsync(session, session.ActiveTurnId);
        return Core.Sessions.InterruptResult.Interrupted;
    }

    /// <summary>
    /// Sends <c>turn/interrupt</c> and, if the turn does not actually end, replaces the app-server.
    /// </summary>
    private async Task InterruptAndEscalateAsync(ManagedSession session, string? turnId)
    {
        var sessionId = session.Info.Id;

        try
        {
            await session.Connection.SendRequestAsync("turn/interrupt", new
            {
                threadId = session.Info.ThreadId,
                turnId,
            }, timeoutSeconds: 15);
        }
        catch (Exception ex)
        {
            // Discarding this task is what hid the failure. The request can be rejected outright —
            // a null or stale turnId is the ordinary case, since ActiveTurnId is only ever populated
            // by a turn/start reply in this process — and the caller was still told "Interrupted".
            // A rejection is not fatal here: the escalation below is what actually stops the turn.
            _log($"[Codex] turn/interrupt rejected for {sessionId}: {ex.Message}", null);
        }

        var deadline = DateTimeOffset.UtcNow + InterruptGraceTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            // turn/completed sets Idle. A different turnId means the turn we were asked to stop is
            // already gone and a new one has started — never escalate into that.
            if (session.Info.Status != "Active" || session.ActiveTurnId != turnId) return;
            await Task.Delay(250);
        }

        if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, session))
            return;

        _log($"[Codex] Interrupt not honoured after {InterruptGraceTimeout.TotalSeconds}s, replacing app-server for {sessionId}", null);

        // "killed" is terminal but explicitly NOT safe-to-write-into: the client holds any queued
        // message until the "idle" below says the replacement is ready. Emitted raw for the same
        // reason as "interrupting" — lifecycle, not transcript.
        StreamEvent?.Invoke(sessionId, new CodexStreamEvent { Type = "status", Content = "killed" });
        // The interrupt ended this turn by replacing the app-server; the resumed session starts with
        // a fresh info, so RedCompute's record of the requested interrupt carries the outcome there.
        session.Info.LastTurnOutcome = Core.Sessions.SessionTurnOutcomes.Interrupted;
        session.Info.LastTurnEndedAt = DateTimeOffset.UtcNow;
        session.Info.LastTurnError = null;
        session.Info.LastTurnFailure = null;

        // Remove before disposing so OnExited sees no session and stays quiet: a forced interrupt
        // must not surface as SessionEnded, which would tell every client the session died.
        _sessions.TryRemove(sessionId, out _);
        DiscardQuestions(session, "cancelled");
        try { await session.Connection.DisposeAsync(); } catch { }

        // The thread lives in Codex's own rollout on disk, so thread/resume reattaches to the same
        // conversation — the turn is lost, the history is not.
        var resumed = await ResumeSessionAsync(sessionId);
        if (resumed == null)
        {
            session.Info.Status = "Error";
            session.Info.StopReason = "resume_failed_after_interrupt";
            session.Info.ProcessId = null;
            session.Info.LastActivity = DateTimeOffset.UtcNow;
            _jobLifecycle.Fail(session.Info, "Turn was force-stopped and the session failed to resume");
            Persist(session.Info);
            SessionUpdated?.Invoke(session.Info);
            StreamEvent?.Invoke(sessionId, new CodexStreamEvent
            {
                Type = "error",
                Content = "Turn was force-stopped and the session failed to resume.",
            });
            return;
        }

        StreamEvent?.Invoke(sessionId, new CodexStreamEvent { Type = "status", Content = "idle" });
    }

    private async Task<ManagedSession?> EnsureLiveAsync(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session)) return session;
        await ResumeSessionAsync(sessionId);
        return _sessions.GetValueOrDefault(sessionId);
    }

    // ===== Inbound ===========================================================================

    private void OnNotification(string sessionId, string method, JsonElement @params)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return;

        switch (method)
        {
            case "account/rateLimits/updated":
                _accountUsage.ApplyNotification(@params);
                return;

            case "serverRequest/resolved":
                if (@params.TryGetProperty("requestId", out var nativeRequest))
                    foreach (var question in session.Questions)
                        if (question.Value.RequestId.GetRawText() == nativeRequest.GetRawText()
                            && session.Questions.TryRemove(question))
                        {
                            question.Value.Dispose();
                            FinishQuestion(session, question.Key, "cancelled", persist: false);
                        }
                return;

            case "turn/started":
                lock (session.TurnGate)
                {
                    if (@params.TryGetProperty("turn", out var startedTurn)
                        && Str(startedTurn, "id") is { } startedId
                        && startedId != session.LastCompletedTurnId)
                    {
                        session.HasCompletedFinalAnswer = false;
                        session.TurnSettled = false;
                        session.ActiveTurnId = startedId;
                        RecordTurnId(session, startedId);
                        session.Info.Status = "Active";
                        session.Info.LastActivity = DateTimeOffset.UtcNow;
                        Persist(session.Info);
                        SessionUpdated?.Invoke(session.Info);
                    }
                }
                return;

            case "turn/completed":
                lock (session.TurnGate)
                    CompleteTurn(session, @params);
                return;

            case "thread/tokenUsage/updated":
                ApplyUsage(session, @params);
                Persist(session.Info);
                SessionUpdated?.Invoke(session.Info);
                return;

            case "thread/name/updated":
                if (@params.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    session.Info.Title = n.GetString();
                    _jobLifecycle.Rename(session.Info);
                    Persist(session.Info);
                    SessionUpdated?.Invoke(session.Info);
                }
                return;
        }

        var itemMethod = method.Replace('.', '/');
        if (itemMethod.StartsWith("item/", StringComparison.Ordinal)
            && Str(@params, "turnId") is { } itemTurnId
            && session.InterruptedTurnIds.Contains(itemTurnId))
            return;

        if (itemMethod == "item/started"
            && @params.ValueKind == JsonValueKind.Object
            && @params.TryGetProperty("item", out var userItem)
            && userItem.ValueKind == JsonValueKind.Object
            && userItem.TryGetProperty("type", out var userItemType)
            && userItemType.ValueKind == JsonValueKind.String
            && CodexEventMapper.NormaliseItemType(userItemType.GetString()) == "userMessage")
        {
            PendingSteer? pending;
            var shouldPersist = false;
            lock (session.SteerGate)
            {
                var eventTurnId = @params.TryGetProperty("turnId", out var turn)
                    && turn.ValueKind == JsonValueKind.String ? turn.GetString() : null;
                var eventClientId = userItem.TryGetProperty("clientId", out var clientId)
                    && clientId.ValueKind == JsonValueKind.String ? clientId.GetString() : null;
                pending = string.Equals(session.PendingSteer?.ExpectedTurnId, eventTurnId, StringComparison.Ordinal)
                    && string.Equals(session.PendingSteer?.MessageUid, eventClientId, StringComparison.Ordinal)
                    ? session.PendingSteer : null;
                if (pending is not null && !pending.Persisted)
                {
                    pending.Persisted = true;
                    shouldPersist = true;
                    if (pending.Committed) session.PendingSteer = null;
                }
            }
            if (pending is not null && shouldPersist)
            {
                var nativeItemId = userItem.TryGetProperty("id", out var itemId)
                    && itemId.ValueKind == JsonValueKind.String ? itemId.GetString() : null;
                PersistSteeredUserMessage(session, pending, nativeItemId);
            }
        }

        // Completion evidence must be captured before mapping: empty text deliberately maps to no display event.
        var completedFinalAnswer = itemMethod == "item/completed"
            && @params.ValueKind == JsonValueKind.Object
            && @params.TryGetProperty("item", out var completedItem)
            && IsExplicitFinalAnswer(completedItem);
        if (completedFinalAnswer) session.HasCompletedFinalAnswer = true;

        foreach (var evt in CodexEventMapper.Map(method, @params, session.MessagePhases))
        {
            if (completedFinalAnswer && evt.Type == "text" && string.IsNullOrWhiteSpace(evt.Content)) continue;
            if (IsFinalOutput(method, @params, evt)) session.HasFinalOutput = true;

            // Text and reasoning arrive twice: streamed as deltas, then whole again on
            // item/completed. The client appends partials into one part, so emitting the complete
            // version too renders the message a second time, concatenated onto itself.
            var broadcast = true;
            if (evt.MessageId is { Length: > 0 } itemId && evt.Type is "text" or "thinking" or "tool_result")
            {
                // Empty starts and summary separators are activity, not delivered summary text.
                if (evt.IsPartial)
                {
                    if (evt.Type != "thinking" || !string.IsNullOrWhiteSpace(evt.Content))
                        session.StreamedItems.Add(itemId);
                }
                // Still persisted — the live client already has this content from the deltas, but
                // partials are never written, so the store would otherwise lose the message.
                else if (session.StreamedItems.Contains(itemId) && evt.Type != "tool_result") broadcast = false;
            }

            Emit(session, evt, broadcast);
        }
    }

    private void CompleteTurn(ManagedSession session, JsonElement parameters)
    {
        var turnId = parameters.TryGetProperty("turn", out var turn) ? Str(turn, "id") : null;
        if (turnId is not null && (turnId == session.LastCompletedTurnId
            || session.ActiveTurnId is { } active && turnId != active)) return;
        if (session.TurnSettled) return;

        RecordTurnId(session, turnId);
        session.LastCompletedTurnId = turnId ?? session.ActiveTurnId;
        RetireOwnerDraft(session);
        PendingSteer? incompleteSteer;
        var persistIncompleteSteer = false;
        lock (session.SteerGate)
        {
            incompleteSteer = session.PendingSteer;
            if (incompleteSteer is not null)
            {
                incompleteSteer.TurnCompleted = true;
                persistIncompleteSteer = incompleteSteer.Committed && !incompleteSteer.Persisted;
                if (persistIncompleteSteer) incompleteSteer.Persisted = true;
                if (incompleteSteer.Persisted) session.PendingSteer = null;
            }
        }
        if (persistIncompleteSteer)
            PersistSteeredUserMessage(session, incompleteSteer!, nativeItemId: null);
        ApplyUsage(session, parameters);
        if (!session.HasFinalOutput
            && CompletionFinalOutput(parameters) is { } recoveredFinal)
        {
            Emit(session, recoveredFinal);
            session.HasFinalOutput = true;
        }
        var failure = ReadCompletionFailure(parameters);
        var error = TurnCompletionError(parameters, session.HasFinalOutput, session.InterruptRequested,
            session.HasCompletedFinalAnswer, failure);
        var outcome = TurnOutcome(parameters, session.InterruptRequested, error);
        if (outcome == SessionTurnOutcomes.Interrupted && session.LastCompletedTurnId is { } interruptedTurnId)
            session.InterruptedTurnIds.Add(interruptedTurnId);
        SettleTurn(session, outcome, error, failure?.Kind);
    }

    private void SettleTurn(ManagedSession session, string outcome, string? completionError, SessionTurnFailure? failure)
    {
        session.TurnSettled = true;
        session.Info.LastTurnOutcome = outcome;
        session.Info.LastTurnError = outcome == Core.Sessions.SessionTurnOutcomes.Failed
            ? Core.Sessions.SessionTurnErrors.Clip(completionError) : null;
        session.Info.LastTurnFailure = outcome == SessionTurnOutcomes.Failed ? failure : null;
        // Same vocabulary as Claude Code: a clean end says "completed", anything else clears
        // the previous turn's reason so callbacks never inherit a stale one.
        session.Info.StopReason = outcome == Core.Sessions.SessionTurnOutcomes.Completed ? "completed" : null;
        session.Info.LastTurnEndedAt = DateTimeOffset.UtcNow;
        session.ActiveTurnId = null;
        session.StreamedItems.Clear();
        session.MessagePhases.Clear();
        // A question belongs to its turn: once the turn ends (an interrupt, or the
        // app-server abandoning the request) nothing is waiting for the answer.
        DiscardQuestions(session, "cancelled");
        session.Info.ActiveTurnQuestionsDisabled = false;
        session.InputMessageUid = null;
        session.Info.Status = "Idle";
        session.Info.LastActivity = DateTimeOffset.UtcNow;
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
        // An interrupted turn is not a completed one: say so in the same vocabulary Claude
        // Code uses, so the client and the transcript stop labelling it completed.
        Emit(session, completionError is not null
            ? new CodexStreamEvent { Type = "error", Content = completionError }
            : new CodexStreamEvent { Type = "status", Content = outcome == Core.Sessions.SessionTurnOutcomes.Interrupted
                ? "interrupted" : "completed" });
        session.HasFinalOutput = false;
        session.HasCompletedFinalAnswer = false;
        session.InterruptRequested = false;
    }

    private static CodexTurnFailure? ReadCompletionFailure(JsonElement parameters)
        => parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("turn", out var turn) && turn.ValueKind == JsonValueKind.Object
            && turn.TryGetProperty("error", out var error)
                ? CodexTurnFailure.Read(error) : null;

    internal static bool IsFinalOutput(
        string method,
        JsonElement parameters,
        CodexStreamEvent evt)
        => evt.Type == "text"
            && method.Replace('.', '/') != "item/started"
            && !string.IsNullOrWhiteSpace(evt.Content)
            && evt.Phase != "commentary"
            && (method.Replace('.', '/').Contains("agentMessage", StringComparison.Ordinal)
                || parameters.ValueKind == JsonValueKind.Object
                    && parameters.TryGetProperty("item", out var item)
                    && item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && CodexEventMapper.NormaliseItemType(type.GetString()) == "agentMessage");

    /// <summary>
    /// How a turn ended. turn/completed carries the turn's status (completed, interrupted, failed);
    /// an interrupt we requested that ended the turn without completing it is interrupted whatever
    /// status the app-server gives. A turn that completed despite an interrupt raced it and won.
    /// </summary>
    internal static string TurnOutcome(JsonElement parameters, bool interruptRequested, string? completionError)
    {
        var status = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("turn", out var turn) && turn.ValueKind == JsonValueKind.Object
            && turn.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString() : null;
        if (string.Equals(status, "interrupted", StringComparison.OrdinalIgnoreCase))
            return Core.Sessions.SessionTurnOutcomes.Interrupted;
        if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
            return completionError is null ? Core.Sessions.SessionTurnOutcomes.Completed : Core.Sessions.SessionTurnOutcomes.Failed;
        // TurnCompletionError treats any non-completed end of a turn we asked to stop as the
        // interruption, including the "failed"/"Interrupted" form the app-server can report.
        if (interruptRequested) return Core.Sessions.SessionTurnOutcomes.Interrupted;
        return completionError is null ? Core.Sessions.SessionTurnOutcomes.Completed : Core.Sessions.SessionTurnOutcomes.Failed;
    }

    internal static string? TurnCompletionError(
        JsonElement parameters,
        bool hasFinalOutput,
        bool interruptRequested,
        bool hasCompletedFinalAnswer = false)
        => TurnCompletionError(parameters, hasFinalOutput, interruptRequested, hasCompletedFinalAnswer,
            ReadCompletionFailure(parameters));

    private static string? TurnCompletionError(JsonElement parameters, bool hasFinalOutput, bool interruptRequested,
        bool hasCompletedFinalAnswer, CodexTurnFailure? failure)
    {
        if (interruptRequested) return null;

        JsonElement turn = default;
        var hasTurn = parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("turn", out turn)
            && turn.ValueKind == JsonValueKind.Object;
        var status = hasTurn && turn.TryGetProperty("status", out var statusElement)
            && statusElement.ValueKind == JsonValueKind.String
                ? statusElement.GetString()
                : null;
        var error = failure?.Message;

        if (!string.IsNullOrWhiteSpace(status)
            && !status.Equals("completed", StringComparison.OrdinalIgnoreCase))
            return error ?? $"Codex turn ended with status '{status}'";

        if (error is not null) return error;

        if (status == "completed" && (hasCompletedFinalAnswer || CompletionContainsExplicitFinalAnswer(turn)))
            return null;

        if (hasFinalOutput || hasTurn && CompletionContainsFinalOutput(turn))
            return null;

        return error ?? "Codex turn completed without final output";
    }

    private static bool CompletionContainsFinalOutput(JsonElement turn)
        => CompletionFinalOutputFromTurn(turn) is not null;

    private static bool IsExplicitFinalAnswer(JsonElement item)
        => item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && CodexEventMapper.NormaliseItemType(type.GetString()) == "agentMessage"
            && item.TryGetProperty("phase", out var phase) && phase.ValueKind == JsonValueKind.String
            && phase.GetString() == "final_answer"
            && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String;

    private static bool CompletionContainsExplicitFinalAnswer(JsonElement turn)
        => turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            && items.EnumerateArray().Any(IsExplicitFinalAnswer);

    internal static CodexStreamEvent? CompletionFinalOutput(JsonElement parameters)
        => parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("turn", out var turn)
            && turn.ValueKind == JsonValueKind.Object
                ? CompletionFinalOutputFromTurn(turn)
                : null;

    private static CodexStreamEvent? CompletionFinalOutputFromTurn(JsonElement turn)
    {
        if (!turn.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
            return null;

        CodexStreamEvent? result = null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || CodexEventMapper.NormaliseItemType(type.GetString()) != "agentMessage")
                continue;
            var phase = item.TryGetProperty("phase", out var phaseElement)
                && phaseElement.ValueKind == JsonValueKind.String
                    ? phaseElement.GetString()
                    : null;
            if (phase == "commentary") continue;
            if (item.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(text.GetString()))
            {
                result = new CodexStreamEvent
                {
                    Type = "text",
                    Content = text.GetString(),
                    MessageId = item.TryGetProperty("id", out var id)
                        && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                    Phase = phase,
                };
            }
        }
        return result;
    }

    /// <summary>
    /// Reads <c>thread/tokenUsage/updated</c>, whose shape is
    /// <c>{tokenUsage: {total: {...}, last: {...}, modelContextWindow}}</c>.
    ///
    /// <c>total</c> is cumulative across the thread. <c>last</c> is one provider response,
    /// including for turns that call the model multiple times.
    /// </summary>
    private static void ApplyUsage(ManagedSession session, JsonElement p)
    {
        var info = session.Info;
        lock (info.PersistenceGate)
            ApplyUsage(info, p, updateContext: session.TurnModel == info.Model);
    }

    internal static void ApplyUsage(CodexSessionInfo info, JsonElement p, bool updateContext = true)
    {
        if (!p.TryGetProperty("tokenUsage", out var usage)) return;

        if (usage.TryGetProperty("total", out var total))
        {
            if (Int(total, "inputTokens") is { } i) info.InputTokens = i;
            if (Int(total, "outputTokens") is { } o) info.OutputTokens = o;
            if (Int(total, "cachedInputTokens") is { } c) info.CachedInputTokens = c;
        }

        usage.TryGetProperty("last", out var lastUsage);
        var sessionCache = ReadCacheCounts(total);
        var latestCache = ReadCacheCounts(lastUsage);
        info.PromptCache = new(sessionCache, LatestRequest: latestCache);

        // `total` is cumulative billing usage across the thread. `last.totalTokens` is the
        // active model invocation's actual working set, which is what the context-fill meter needs.
        if (updateContext && usage.TryGetProperty("last", out var last) &&
            Int(last, "totalTokens") is { } contextTokens)
            info.ContextTokens = contextTokens;

        // The real window for this model on this account — smaller than the published spec figure,
        // so trust it over anything a quality mode declares.
        if (updateContext && Int(usage, "modelContextWindow") is { } w) info.ContextWindow = w;
    }

    private static PromptCacheCounts? ReadCacheCounts(JsonElement usage) =>
        PromptCacheCounts.From(Long(usage, "inputTokens"), Long(usage, "cachedInputTokens"));

    private static long? Long(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count)
            ? count
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    /// <summary>
    /// Stamps the turn uid, broadcasts, and persists — in that order, so the streamed transcript and
    /// the one rebuilt from the database group their parts identically.
    /// </summary>
    private void Emit(ManagedSession session, CodexStreamEvent evt, bool broadcast = true)
    {
        if (evt.Type is "status" or "error")
            session.CurrentTurnUid = null;
        else
            evt.MessageUid = session.CurrentTurnUid ??= Guid.NewGuid().ToString("N");

        if (broadcast) StreamEvent?.Invoke(session.Info.Id, evt);
        else if (evt.Type == "thinking" && !evt.IsPartial)
        {
            // Settle the existing live square without echoing its streamed summary.
            // Persist the authoritative full item below exactly once.
            StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
            {
                Type = "thinking", Content = "", MessageId = evt.MessageId,
                MessageUid = evt.MessageUid, IsPartial = false,
            });
        }

        if (evt.IsPartial) return; // partials are deltas of a part we persist once, on completion

        _store.AddMessage(new CodexMessageRecord
        {
            SessionId = session.Info.Id,
            Role = "assistant",
            EventType = evt.Type,
            Content = evt.Content,
            ToolName = evt.ToolName,
            ToolInput = evt.ToolInput is null ? null : JsonSerializer.Serialize(evt.ToolInput),
            ToolResult = evt.ToolResult,
            MessageId = evt.MessageId,
            Phase = evt.Phase,
            MessageUid = evt.MessageUid,
            AttachmentsJson = evt.Attachments is { Count: > 0 }
                ? JsonSerializer.Serialize(evt.Attachments)
                : null,
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    // ===== Server-initiated requests ==========================================================

    /// <summary>
    /// The server blocks until these are answered, so every branch must reply — including the
    /// unknown-method fallback, or an unrecognised request stalls the turn forever.
    /// </summary>
    private async Task OnServerRequestAsync(string sessionId, CodexAppServerConnection conn,
        JsonElement id, string method, JsonElement @params)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || !ReferenceEquals(conn, session.Connection)) return;

        try
        {
            if (method == "item/tool/call" && EnableOwnerDraftTool)
            {
                await HandleOwnerDraftAsync(session, conn, id, @params, () =>
                    _sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(current, session)
                    && ReferenceEquals(current.Connection, conn));
                return;
            }
            if (SessionExecutionProfile.IsConversationOnly(session.Info.ExecutionProfile))
            {
                switch (method)
                {
                    case "item/commandExecution/requestApproval":
                    case "item/fileChange/requestApproval":
                    case "applyPatchApproval":
                    case "execCommandApproval":
                        await conn.RespondAsync(id, new { decision = "decline" });
                        return;
                    case "item/permissions/requestApproval":
                        await conn.RespondAsync(id, new { permissions = new { }, scope = "turn" });
                        return;
                    case "item/tool/requestUserInput":
                        await conn.RespondErrorAsync(id, "Tools are disabled for conversation-only sessions");
                        return;
                }
            }

            if (session.Info.AccessLevel != Core.Sessions.SessionAccessLevels.Full && IsApprovalMethod(method))
            {
                // ask (and a row with no resolved level, which fails closed to ask): a person decides.
                await HandleApprovalRequestAsync(session, id, method, @params);
                return;
            }

            switch (method)
            {
                // full: parity with Claude Code's bypassPermissions, these never reach the user.
                // Accepted for the session, each in its own schema word (codex-cli 0.163.0): v2
                // acceptForSession, the legacy v1 ReviewDecision approved_for_session.
                case "item/commandExecution/requestApproval":
                case "item/fileChange/requestApproval":
                case "applyPatchApproval":
                case "execCommandApproval":
                    await conn.RespondAsync(id, ApprovalResponse(method, @params, Core.Sessions.SessionPermissionDecisions.AllowSession));
                    return;

                case "item/permissions/requestApproval":
                    await conn.RespondAsync(id, new { permissions = new { }, scope = "session" });
                    return;

                // The one thing the model asks on purpose — the AskUserQuestion analogue.
                case "item/tool/requestUserInput":
                    if (session.Info.Unattended || session.Info.ActiveTurnQuestionsDisabled)
                        await conn.RespondErrorAsync(id, SessionTurnQuestions.NoResponder);
                    else
                        HandleUserInputRequest(session, id, @params);
                    return;

                default:
                    _log($"[Codex] Unhandled server request '{method}' — declining to avoid a stalled turn", null);
                    await conn.RespondErrorAsync(id, $"Unhandled request: {method}");
                    return;
            }
        }
        catch (Exception ex)
        {
            _log($"[Codex] Failed to answer server request '{method}': {ex.Message}", null);
        }
    }

    internal static bool IsApprovalMethod(string method) => method is "item/commandExecution/requestApproval"
        or "item/fileChange/requestApproval" or "applyPatchApproval" or "execCommandApproval" or "item/permissions/requestApproval";

    /// <summary>
    /// Parks one approval as a permission card, or declines it at once when the session is
    /// unattended. Live control state: the card is never a transcript record.
    /// </summary>
    private async Task HandleApprovalRequestAsync(ManagedSession session, JsonElement id, string method, JsonElement @params)
    {
        var requestId = "approval-" + id.GetRawText().Trim('"');
        var permission = new Core.Sessions.PendingPermissionRequest
        {
            ToolName = ApprovalToolName(method),
            ToolUseId = Str(@params, "itemId") ?? Str(@params, "callId"),
            Summary = ApprovalSummary(method, @params),
            Description = Approval(method, @params).Description,
            Input = @params.ValueKind == JsonValueKind.Object ? @params.Clone() : EmptyJsonObject,
            Cwd = Str(@params, "cwd") ?? session.Info.ProjectPath,
        };

        if (session.Info.Unattended)
        {
            _log($"[Codex] Session {session.Info.Id} is unattended; declined {method} ({permission.Summary})", null);
            await session.Connection.RespondAsync(id, ApprovalResponse(method, @params, Core.Sessions.SessionPermissionDecisions.Deny));
            StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
            {
                Type = "permission_denied", Kind = Core.Sessions.PendingSessionQuestion.PermissionKind,
                RequestId = requestId, ToolName = permission.ToolName, MessageId = permission.ToolUseId,
                Content = Core.Sessions.SessionAccessNotices.UnattendedDenial(session.Info.AccessLevel,
                    $"{permission.ToolName} ({permission.Summary})"),
                Permission = permission, MessageUid = session.CurrentTurnUid,
            });
            return;
        }

        var askedAt = DateTimeOffset.UtcNow;
        var pending = new PendingApproval
        {
            RpcId = id.Clone(), Method = method, RequestId = requestId, Params = permission.Input,
            Permission = permission, AskedAt = askedAt, ExpiresAt = askedAt + ApprovalTimeout,
        };
        if (!session.Approvals.TryAdd(requestId, pending)) return;
        pending.Expiry = new Timer(_ => ExpireApproval(session, requestId), null, ApprovalTimeout, Timeout.InfiniteTimeSpan);

        _log($"[Codex] Session {session.Info.Id} parked on a permission for {method} (request {requestId})", null);
        StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
        {
            Type = "question", Kind = Core.Sessions.PendingSessionQuestion.PermissionKind,
            RequestId = requestId, ToolName = permission.ToolName, ToolInput = permission.Input.ToString(),
            MessageId = permission.ToolUseId, Permission = permission, MessageUid = session.CurrentTurnUid,
        });
        session.Info.Status = "Waiting";
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
    }

    /// <summary>
    /// Writes a person's decision on a parked approval. Null when the request is not an approval
    /// of this session (an ordinary question goes through <see cref="SubmitQuestionAnswer"/>).
    /// </summary>
    public Core.Sessions.QuestionAnswerResult? SubmitApprovalDecision(string sessionId, string requestId, string? decision)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return null;
        if (!session.Approvals.ContainsKey(requestId)) return null;
        if (!Core.Sessions.SessionPermissionDecisions.IsKnown(decision))
            return Core.Sessions.QuestionAnswerResult.InvalidDecision;
        if (!session.Approvals.TryRemove(requestId, out var pending))
            return Core.Sessions.QuestionAnswerResult.RequestNotFound;
        pending.Dispose();

        _ = session.Connection.RespondAsync(pending.RpcId, ApprovalResponse(pending.Method, pending.Params, decision!));
        _log($"[Codex] Permission {requestId} ({pending.Method}) {decision} on session {sessionId}", null);
        ResolveApproval(session, requestId, decision!, decision);
        return decision == Core.Sessions.SessionPermissionDecisions.Deny
            ? Core.Sessions.QuestionAnswerResult.Denied
            : Core.Sessions.QuestionAnswerResult.Allowed;
    }

    private void ExpireApproval(ManagedSession session, string requestId)
    {
        if (!session.Approvals.TryRemove(requestId, out var pending)) return;
        pending.Dispose();
        _log($"[Codex] Permission {requestId} on session {session.Info.Id} went unanswered for " +
             $"{ApprovalTimeout.TotalMinutes:0} minutes, declining", null);
        _ = session.Connection.RespondAsync(pending.RpcId,
            ApprovalResponse(pending.Method, pending.Params, Core.Sessions.SessionPermissionDecisions.Deny));
        ResolveApproval(session, requestId, "timeout", Core.Sessions.SessionPermissionDecisions.Deny);
    }

    /// <summary>Content is the decision (or timeout / cancelled); decision is set when one was made or an expiry denied it.</summary>
    private void ResolveApproval(ManagedSession session, string requestId, string outcome, string? decision = null)
    {
        StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
        {
            Type = "question_resolved", RequestId = requestId, Content = outcome, Decision = decision,
            Kind = Core.Sessions.PendingSessionQuestion.PermissionKind, MessageUid = session.CurrentTurnUid,
        });
        if (session.Info.Status == "Waiting" && session.Approvals.IsEmpty && session.Questions.IsEmpty)
            session.Info.Status = "Active";
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
    }

    /// <summary>
    /// The decision in each request's own vocabulary (codex-cli 0.163.0 app-server schema):
    /// v2 command and file approvals accept / acceptForSession / decline; the legacy v1 requests
    /// approved / approved_for_session / denied; a permissions request grants what it asked for,
    /// for the turn or the session, or nothing.
    /// </summary>
    internal static object ApprovalResponse(string method, JsonElement @params, string decision)
    {
        var allow = decision != Core.Sessions.SessionPermissionDecisions.Deny;
        var forSession = decision == Core.Sessions.SessionPermissionDecisions.AllowSession;
        return method switch
        {
            "applyPatchApproval" or "execCommandApproval" => new
            {
                decision = !allow ? "denied" : forSession ? "approved_for_session" : "approved",
            },
            "item/permissions/requestApproval" => new
            {
                permissions = allow && @params.ValueKind == JsonValueKind.Object
                    && @params.TryGetProperty("permissions", out var requested) && requested.ValueKind == JsonValueKind.Object
                        ? requested
                        : EmptyJsonObject,
                scope = forSession ? "session" : "turn",
            },
            _ => new { decision = !allow ? "decline" : forSession ? "acceptForSession" : "accept" },
        };
    }

    private static string ApprovalToolName(string method) => method switch
    {
        "item/commandExecution/requestApproval" or "execCommandApproval" => "commandExecution",
        "item/fileChange/requestApproval" or "applyPatchApproval" => "fileChange",
        _ => "permissions",
    };

    internal static string ApprovalSummary(string method, JsonElement @params) => Approval(method, @params).Summary;

    /// <summary>The exact command or write root for the card; Codex's own reason kept apart.</summary>
    internal static (string Summary, string? Description) Approval(string method, JsonElement @params)
    {
        var reason = Str(@params, "reason");
        var exact = method switch
        {
            "item/commandExecution/requestApproval" => Str(@params, "command"),
            "execCommandApproval" => @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("command", out var argv)
                && argv.ValueKind == JsonValueKind.Array
                    ? string.Join(' ', argv.EnumerateArray().Select(part => part.ToString()))
                    : null,
            "item/fileChange/requestApproval" or "applyPatchApproval" =>
                Str(@params, "grantRoot") is { } root ? $"Write files under {root}" : null,
            _ => null,
        };
        var fallback = method switch
        {
            "item/commandExecution/requestApproval" or "execCommandApproval" => "Run a command",
            "item/fileChange/requestApproval" or "applyPatchApproval" => "Apply file changes",
            _ => "Grant additional permissions",
        };
        return Core.Sessions.PermissionSummaries.Of(exact, reason, fallback);
    }

    private static string? Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    public Core.Sessions.SessionAccessState? GetAccessState(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session)) return session.Info.Access;
        return _store.FindSession(sessionId) is { } record
            ? new(record.AccessLevel, record.MaxAccessLevel, record.Unattended, record.AccessLevelBeforePlan, record.AccessLevelSource)
            : null;
    }

    /// <summary>
    /// Persists an access state RedCompute already authorized. Codex launches the same way at ask
    /// and full (on-request, workspace-write); the level decides how approvals are answered, so a
    /// live change applies to the next approval request.
    /// </summary>
    public bool SetAccessState(string sessionId, Core.Sessions.SessionAccessState state)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            session.Info.Access = state;
            if (state.Unattended)
                foreach (var requestId in session.Questions.Keys)
                    DeclineQuestion(session, requestId, "declined", SessionTurnQuestions.NoResponder);
            Persist(session.Info);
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

    internal bool TrySetInferenceSettings(string sessionId, string? model, string? effort)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            var info = session.Info;
            lock (info.PersistenceGate)
            {
                var previous = (info.Model, info.Effort, info.QualityTier, info.ContextWindow, info.ContextTokens);
                if (model != info.Model)
                {
                    info.Model = model;
                    info.QualityTier = null;
                    info.ContextWindow = null;
                    info.ContextTokens = null;
                }
                info.Effort = effort;
                try
                {
                    Persist(info);
                }
                catch
                {
                    (info.Model, info.Effort, info.QualityTier, info.ContextWindow, info.ContextTokens) = previous;
                    throw;
                }
            }
            SessionUpdated?.Invoke(info);
            return true;
        }

        var record = _store.FindSession(sessionId);
        if (record is null || string.IsNullOrWhiteSpace(record.ThreadId)) return false;
        if (model != record.Model)
        {
            record.Model = model;
            record.QualityTier = null;
            record.ContextWindow = null;
            record.ContextTokens = null;
        }
        record.Effort = effort;
        _store.SaveSession(record);
        return true;
    }

    private void HandleUserInputRequest(ManagedSession session, JsonElement id, JsonElement @params)
    {
        var itemId = @params.TryGetProperty("itemId", out var i) ? i.GetString() ?? "" : "";
        @params.TryGetProperty("questions", out var questions);

        if (string.IsNullOrWhiteSpace(itemId) || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() == 0)
        {
            _ = session.Connection.RespondErrorAsync(id, "Invalid question request");
            return;
        }

        var askedAt = DateTimeOffset.UtcNow;
        var timeout = QuestionTimeout;
        if (Int(@params, "autoResolutionMs") is int nativeTimeout && nativeTimeout > 0)
            timeout = TimeSpan.FromMilliseconds(Math.Min(nativeTimeout, timeout.TotalMilliseconds));
        var pending = new PendingQuestion(id.Clone(), itemId, questions.Clone(), @params.Clone(), askedAt)
        {
            ExpiresAt = askedAt + timeout,
            InputMessageUid = session.InputMessageUid,
        };
        pending.Expiry = new Timer(_ => DeclineQuestion(session, itemId, "timeout",
            "The question expired. Continue where possible and report any missing input."), null, timeout, Timeout.InfiniteTimeSpan);
        if (!session.Questions.TryAdd(itemId, pending))
        {
            pending.Dispose();
            return;
        }

        Emit(session, new CodexStreamEvent
        {
            Type = "question",
            Content = questions.ValueKind == JsonValueKind.Undefined ? null : questions.ToString(),
            MessageId = itemId,
            RequestId = itemId,
        });

        session.Info.Status = "Waiting";
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
    }

    /// <summary>
    /// Drops every parked question without answering and tells clients which way it went, as Claude
    /// does on every resolution path. Control state, not conversation: raised live only, never
    /// written to the transcript, so history and hydration are unchanged.
    /// </summary>
    private void DiscardQuestions(ManagedSession session, string outcome)
    {
        foreach (var requestId in session.Approvals.Keys)
        {
            if (!session.Approvals.TryRemove(requestId, out var approval)) continue;
            approval.Dispose();
            StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
            {
                Type = "question_resolved", RequestId = requestId, Content = outcome,
                Kind = Core.Sessions.PendingSessionQuestion.PermissionKind, MessageUid = session.CurrentTurnUid,
            });
        }
        foreach (var itemId in session.Questions.Keys)
        {
            if (!session.Questions.TryRemove(itemId, out var pending)) continue;
            pending.Dispose();
            StreamEvent?.Invoke(session.Info.Id, new CodexStreamEvent
            {
                Type = "question_resolved", MessageId = itemId, RequestId = itemId, Content = outcome,
                MessageUid = session.CurrentTurnUid,
            });
        }
    }

    /// <summary>
    /// Questions a live session is parked on, with the earlier Leaf or native deadline.
    /// </summary>
    public IReadOnlyList<Core.Sessions.PendingSessionQuestion> GetPendingQuestions(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return [];
        return session.Questions.Values
            .Select(q => new Core.Sessions.PendingSessionQuestion
            {
                RequestId = q.ItemId,
                ToolName = "requestUserInput",
                ToolUseId = q.ItemId,
                Questions = q.Questions.ValueKind == JsonValueKind.Undefined ? EmptyJsonArray : q.Questions,
                Input = q.Params.ValueKind == JsonValueKind.Undefined ? EmptyJsonObject : q.Params,
                AskedAt = q.AskedAt,
                ExpiresAt = q.ExpiresAt,
                InputMessageUid = q.InputMessageUid,
            })
            .Concat(session.Approvals.Values.Select(a => new Core.Sessions.PendingSessionQuestion
            {
                RequestId = a.RequestId,
                Kind = Core.Sessions.PendingSessionQuestion.PermissionKind,
                Permission = a.Permission,
                ToolName = a.Permission.ToolName,
                ToolUseId = a.Permission.ToolUseId,
                Questions = EmptyJsonArray,
                Input = a.Params,
                AskedAt = a.AskedAt,
                ExpiresAt = a.ExpiresAt,
            }))
            .OrderBy(q => q.AskedAt)
            .ToArray();
    }

    private static readonly JsonElement EmptyJsonArray = JsonDocument.Parse("[]").RootElement.Clone();
    private static readonly JsonElement EmptyJsonObject = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>
    /// Answers whatever single question is outstanding, for callers that only have free text and no
    /// question id. Refuses when there is more than one, since guessing which to answer would put
    /// the reply against the wrong question.
    /// </summary>
    public bool SubmitSingleAnswer(string sessionId, string answer)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return false;
        if (session.Questions.Count != 1) return false;

        var itemId = session.Questions.Keys.First();
        return SubmitQuestionAnswer(sessionId, new Core.Sessions.SessionQuestionAnswer
        {
            RequestId = itemId,
            Response = answer,
        });
    }

    /// <summary>
    /// Answers a parked question. Returns false when the id is unknown or already answered.
    ///
    /// Codex keys its answers map by question id, while the caller may supply answers keyed by
    /// question *text*, positionally, or as one freeform response — so the parked question list is
    /// the authority for turning any of those into ids.
    /// </summary>
    public bool SubmitQuestionAnswer(string sessionId, Core.Sessions.SessionQuestionAnswer answer)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return false;
        if (answer.Decline)
            return DeclineQuestion(session, answer.RequestId, "declined", answer.DeclineReason ?? "User declined to answer");
        if (!session.Questions.TryRemove(answer.RequestId, out var pending)) return false;

        pending.Dispose();
        var answers = BuildQuestionAnswers(pending.Questions, answer);
        var receipt = AnswerReceipt(pending.Questions, answers);
        _ = session.Connection.RespondAsync(pending.RequestId, new { answers });
        FinishQuestion(session, answer.RequestId, "answered", answerReceipt: receipt);
        return true;
    }

    internal sealed record NativeQuestionAnswer([property: JsonPropertyName("answers")] string[] Answers);

    internal static Dictionary<string, NativeQuestionAnswer> BuildQuestionAnswers(JsonElement questions, SessionQuestionAnswer answer)
    {
        var ids = QuestionIds(questions);
        var payload = new Dictionary<string, NativeQuestionAnswer>();
        if (answer.Answers is { Count: > 0 })
        {
            var byText = QuestionTextToId(questions);
            foreach (var (text, value) in answer.Answers)
                if (byText.TryGetValue(text, out var id))
                    payload[id] = new NativeQuestionAnswer([value]);
        }

        if (payload.Count == 0 && answer.PositionalAnswers is { Count: > 0 })
            for (var i = 0; i < answer.PositionalAnswers.Count && i < ids.Count; i++)
                payload[ids[i]] = new NativeQuestionAnswer([answer.PositionalAnswers[i]]);

        if (payload.Count == 0 && answer.Response is not null && ids.Count > 0)
            payload[ids[0]] = new NativeQuestionAnswer([answer.Response]);
        return payload;
    }

    // Store the exact user-visible values from the native response, keyed by native question id.
    // The receipt carries its own prompt so a page need not include the opening record.
    private static string AnswerReceipt(JsonElement questions, IReadOnlyDictionary<string, NativeQuestionAnswer> submitted)
    {
        var answers = new Dictionary<string, string[]>();
        var secretIds = new HashSet<string>();
        foreach (var question in questions.EnumerateArray())
        {
            if (question.ValueKind != JsonValueKind.Object || !question.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String || idValue.GetString() is not { } id)
                continue;
            if (question.TryGetProperty("isSecret", out var secret) && secret.ValueKind != JsonValueKind.False)
                secretIds.Add(id);
            else if (submitted.TryGetValue(id, out var answer))
                answers[id] = answer.Answers;
        }
        foreach (var id in secretIds) answers.Remove(id);

        return JsonSerializer.Serialize(new { type = "codex-question-answer", version = 1, questions, answers });
    }

    private bool DeclineQuestion(ManagedSession session, string requestId, string outcome, string reason)
    {
        if (!session.Questions.TryRemove(requestId, out var pending)) return false;
        pending.Dispose();
        _ = session.Connection.RespondErrorAsync(pending.RequestId, reason);
        FinishQuestion(session, requestId, outcome);
        return true;
    }

    private void FinishQuestion(ManagedSession session, string requestId, string outcome, bool persist = true, string? answerReceipt = null)
    {
        var resolved = new CodexStreamEvent
        {
            Type = "question_resolved", MessageId = requestId, RequestId = requestId, Content = outcome,
            ToolResult = answerReceipt,
        };
        if (persist) Emit(session, resolved);
        else StreamEvent?.Invoke(session.Info.Id, resolved);
        if (session.Info.Status == "Waiting" && session.Questions.IsEmpty && session.Approvals.IsEmpty)
            session.Info.Status = "Active";
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);
    }

    // ===== Titles =============================================================================

    /// <summary>
    /// Codex never names a thread on its own — every thread comes back with <c>name: null</c>, and
    /// <c>thread/name/set</c> is the client's job. Claude Code's CLI generates its own title, so
    /// without this a Codex discussion sits untitled in the sidebar forever.
    ///
    /// A deterministic title derived from the opening message is applied immediately so the
    /// sidebar is never blank. When configured, a separately audited asynchronous inference then
    /// upgrades it using the provider's entity-backed quality tier.
    /// </summary>
    private void EnsureTitle(ManagedSession session, string firstUserMessage,
        IReadOnlyList<TitleAttachment> attachments)
    {
        if (!string.IsNullOrWhiteSpace(session.Info.Title)) return;

        var derived = DeriveTitle(firstUserMessage, attachments);
        if (derived != null) ApplyTitle(session, derived);

        if (!SessionExecutionProfile.IsConversationOnly(session.Info.ExecutionProfile)
            && _titleQualityTier() is { } qualityTier)
        {
            var candidate = new Lazy<Task>(
                () => GenerateTitleAsync(session, firstUserMessage, attachments, qualityTier),
                LazyThreadSafetyMode.ExecutionAndPublication);
            var tracked = _titleTasks.GetOrAdd(session.Info.Id, candidate);
            if (ReferenceEquals(tracked, candidate))
                _ = tracked.Value.ContinueWith(
                    completed => { _titleTasks.TryRemove(session.Info.Id, out _); },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
    }

    private async Task GenerateTitleAsync(
        ManagedSession session,
        string firstUserMessage,
        IReadOnlyList<TitleAttachment> attachments,
        string qualityTier)
    {
        var opening = StripContext(firstUserMessage);
        if (string.IsNullOrWhiteSpace(opening) && attachments.Count == 0) return;

        var provider = session.Info.ProviderEntity ?? "codex";
        if (!_qualityModes.TryResolveRequested(qualityTier, provider, out var quality)
            || quality is null)
        {
            _log($"[Codex] Title generation skipped for {session.Info.Id}: " +
                 $"quality tier '{qualityTier}' has no model for provider '{provider}'", null);
            return;
        }

        var titleJob = _jobLifecycle.StartTitleGeneration(
            session.Info, quality.QualityTier, quality.Model);
        if (titleJob is null)
        {
            _log($"[Codex] Title generation skipped for {session.Info.Id}: " +
                 "the parent session has no verified job provenance", null);
            return;
        }

        try
        {
            var result = await _exec.ExecuteExecAsync(
                BuildTitlePrompt(opening, attachments),
                container: null,
                workingDir: null,
                model: quality.Model,
                sandbox: "read-only",
                timeout: Math.Clamp(quality.TimeoutSeconds ?? 60, 10, 600),
                _lifetimeCts.Token,
                effort: quality.Effort);

            if (!result.Success)
            {
                var error = result.Error ?? "Title inference returned no result";
                _jobLifecycle.FailTitleGeneration(titleJob, error);
                _log($"[Codex] Title generation failed for {session.Info.Id}: {error}", null);
                return;
            }

            var title = CleanGeneratedTitle(result.Text ?? "");
            if (title is null)
            {
                const string error = "Title inference returned an invalid title";
                _jobLifecycle.FailTitleGeneration(titleJob, error);
                _log($"[Codex] {error} for {session.Info.Id}", null);
                return;
            }

            ApplyTitle(session, title);
            _jobLifecycle.CompleteTitleGeneration(
                titleJob,
                title,
                result.Model ?? quality.Model,
                quality.QualityTier,
                result.InputTokens,
                result.OutputTokens,
                result.CostUsd);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            _jobLifecycle.CancelTitleGeneration(titleJob);
        }
        catch (Exception ex)
        {
            _jobLifecycle.FailTitleGeneration(titleJob, ex.Message);
            _log($"[Codex] Title generation failed for {session.Info.Id}: {ex.Message}", null);
        }
    }

    internal static string BuildTitlePrompt(string opening, IReadOnlyList<TitleAttachment>? attachments = null)
        => SessionTitleFormatter.BuildPrompt(opening, attachments);

    /// <summary>Models editorialise. Strip wrappers and reject prose instead of replacing a safe fallback.</summary>
    public static string? CleanGeneratedTitle(string raw)
        => SessionTitleFormatter.CleanGenerated(raw);

    private void ApplyTitle(ManagedSession session, string title)
    {
        if (session.Info.Title == title) return;
        session.Info.Title = title;
        _jobLifecycle.Rename(session.Info);
        Persist(session.Info);
        SessionUpdated?.Invoke(session.Info);

        // Push it back to Codex too, so the thread is recognisable in the CLI and desktop app.
        if (session.Info.ThreadId is { } threadId)
            _ = session.Connection
                .SendRequestAsync("thread/name/set", new { threadId, name = title }, timeoutSeconds: 15)
                .ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        _log($"[Codex] thread/name/set failed: {t.Exception?.GetBaseException().Message}", null);
                }, TaskScheduler.Default);
    }

    /// <summary>
    /// Removes Nova's injected &lt;nova-context&gt; preamble and any other markup, leaving what the
    /// user actually typed. Without this every title — and every title prompt — would start with
    /// "&lt;nova-context timestamp=...".
    /// </summary>
    public static string StripContext(string? message)
        => SessionTitleFormatter.StripContext(message);

    /// <summary>
    /// Turns an opening message into a short label, used as the immediate title and as the fallback
    /// when model-generated naming is off or fails.
    /// </summary>
    public static string? DeriveTitle(string? message, IReadOnlyList<TitleAttachment>? attachments = null)
        => SessionTitleFormatter.DeriveFallback(message, attachments);

    private static List<string> QuestionIds(JsonElement questions)
    {
        var ids = new List<string>();
        if (questions.ValueKind != JsonValueKind.Array) return ids;
        foreach (var q in questions.EnumerateArray())
            if (q.TryGetProperty("id", out var qid) && qid.ValueKind == JsonValueKind.String)
                ids.Add(qid.GetString()!);
        return ids;
    }

    private static Dictionary<string, string> QuestionTextToId(JsonElement questions)
    {
        var map = new Dictionary<string, string>();
        if (questions.ValueKind != JsonValueKind.Array) return map;
        foreach (var q in questions.EnumerateArray())
        {
            if (!q.TryGetProperty("id", out var qid) || qid.ValueKind != JsonValueKind.String) continue;
            foreach (var field in new[] { "question", "text", "prompt", "label" })
                if (q.TryGetProperty(field, out var t) && t.ValueKind == JsonValueKind.String)
                {
                    map[t.GetString()!] = qid.GetString()!;
                    break;
                }
        }
        return map;
    }

    // ===== Querying ==========================================================================

    public List<CodexSessionInfo> GetSessions(int limit = 20, bool includeDismissed = false)
    {
        var live = _sessions.Values.Select(s => s.Info).ToList();
        var liveIds = live.Select(l => l.Id).ToHashSet();
        var stored = _store.GetRecentSessions(liveIds, limit, includeDismissed).Select(ToInfo);
        return live.Concat(stored).OrderByDescending(s => s.LastActivity ?? s.StartedAt).Take(limit).ToList();
    }

    public (CodexSessionInfo? Info, List<CodexMessageRecord> Messages) GetSession(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var live))
            return (live.Info, _store.GetMessages(sessionId));

        var record = _store.FindSession(sessionId);
        return record == null ? (null, []) : (ToInfo(record), _store.GetMessages(sessionId));
    }

    /// <summary>
    /// <see cref="GetSession"/>'s Info without the messages: the same live object or the same
    /// mapping of the session row. No field of it is derived from messages.
    /// </summary>
    public CodexSessionInfo? GetSessionInfo(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var live))
            return live.Info;
        return _store.FindSession(sessionId) is { } record ? ToInfo(record) : null;
    }

    internal string? InputModel(CodexSessionInfo info, bool activeTurn)
        => activeTurn && _sessions.TryGetValue(info.Id, out var session) && info.Status == "Active"
            ? session.TurnModel : info.Model;

    public bool IsLive(string sessionId) => _sessions.ContainsKey(sessionId);

    public async Task StopAllAsync()
    {
        foreach (var id in _sessions.Keys.ToList())
            await StopSessionAsync(id, "service_shutdown");
    }

    // ===== Mapping ===========================================================================

    private void Persist(CodexSessionInfo info)
    {
        lock (info.PersistenceGate)
        {
            var record = new CodexSessionRecord
            {
                Id = info.Id,
                ProjectName = info.ProjectName,
                ProjectPath = info.ProjectPath,
                Placement = info.Placement,
                ScratchDirectory = info.ScratchDirectory,
                HistoryMode = info.HistoryMode,
                RepositoryId = info.RepositoryId,
                Status = info.Status,
                StartedAt = info.StartedAt,
                Model = info.Model,
                Title = info.Title,
                MessageCount = info.MessageCount,
                CostUsd = info.CostUsd,
                InputTokens = info.InputTokens,
                PromptCache = info.PromptCache,
                OutputTokens = info.OutputTokens,
                CachedInputTokens = info.CachedInputTokens,
                ContextTokens = info.ContextTokens,
                JobId = info.JobId,
                ThreadId = info.ThreadId,
                ProcessId = info.ProcessId,
                LastActivity = info.LastActivity,
                Effort = info.Effort,
                QualityTier = info.QualityTier,
                ProviderEntity = info.ProviderEntity,
                DeveloperInstructions = info.DeveloperInstructions,
                ExecutionProfile = info.ExecutionProfile,
                AccessLevel = info.AccessLevel,
                MaxAccessLevel = info.MaxAccessLevel,
                AccessLevelBeforePlan = info.AccessLevelBeforePlan,
                Unattended = info.Unattended,
                AccessLevelSource = info.AccessLevelSource,
                Source = info.Source,
                ContextWindow = info.ContextWindow,
                UserId = info.UserId,
                UserName = info.UserName,
                UserAvatarUrl = info.UserAvatarUrl,
                StopReason = info.StopReason,
                StoppedAt = info.StoppedAt,
            };
            _store.SaveSession(record);
            // The store stamped the row's node at insert and keeps it after: the info reports that.
            info.NodeId = record.NodeId;
            info.Placement = record.Placement;
        }
    }

    private static CodexSessionInfo ToInfo(CodexSessionRecord r) => new()
    {
        Id = r.Id,
        ProjectName = r.ProjectName,
        ProjectPath = r.ProjectPath,
        NodeId = r.NodeId,
        Placement = r.Placement,
        ScratchDirectory = r.ScratchDirectory,
        HistoryMode = r.HistoryMode,
        RepositoryId = r.RepositoryId,
        Status = r.Status,
        StartedAt = r.StartedAt,
        Model = r.Model,
        Title = r.Title,
        MessageCount = r.MessageCount,
        CostUsd = r.CostUsd,
        InputTokens = r.InputTokens,
        PromptCache = r.PromptCache,
        OutputTokens = r.OutputTokens,
        CachedInputTokens = r.CachedInputTokens,
        ContextTokens = r.ContextTokens,
        JobId = r.JobId,
        ThreadId = r.ThreadId,
        ProcessId = r.ProcessId,
        LastActivity = r.LastActivity,
        Effort = r.Effort,
        QualityTier = r.QualityTier,
        ProviderEntity = r.ProviderEntity,
        DeveloperInstructions = r.DeveloperInstructions,
        ExecutionProfile = r.ExecutionProfile,
        AccessLevel = r.AccessLevel,
        MaxAccessLevel = r.MaxAccessLevel,
        AccessLevelBeforePlan = r.AccessLevelBeforePlan,
        Unattended = r.Unattended,
        AccessLevelSource = r.AccessLevelSource,
        Source = r.Source,
        ContextWindow = r.ContextWindow,
        UserId = r.UserId,
        UserName = r.UserName,
        UserAvatarUrl = r.UserAvatarUrl,
        StopReason = r.StopReason,
        StoppedAt = r.StoppedAt,
    };

    public async ValueTask DisposeAsync()
    {
        _lifetimeCts.Cancel();
        await StopAllAsync();
        await Task.WhenAll(_titleTasks.Values
            .Where(task => task.IsValueCreated)
            .Select(task => task.Value));
        _lifetimeCts.Dispose();
    }
}
