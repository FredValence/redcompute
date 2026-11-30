using System.IO;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AntigravityProvider
{
    public async Task<bool> SendInputAsync(string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson = null, string? messageUid = null)
        => (await TrySendInputAsync(sessionId, input, attachmentsJson, messageUid, null)).Status == SessionInputDeliveryStatus.Accepted;

    public async Task<bool> SendInputAsync(string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson, string? messageUid, string? displayContent)
        => (await TrySendInputAsync(sessionId, input, attachmentsJson, messageUid, displayContent)).Status == SessionInputDeliveryStatus.Accepted;

    public Task<SessionInputDeliveryResult> TrySendInputAsync(string sessionId, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson = null, string? messageUid = null)
        => TrySendInputAsync(sessionId, input, attachmentsJson, messageUid, null);

    public async Task<SessionInputDeliveryResult> TrySendInputAsync(string id, IReadOnlyList<SessionInputPart> input,
        string? attachmentsJson, string? messageUid, string? displayContent)
    {
        if (!_sessions.TryGetValue(id, out var session))
            return SessionInputDeliveryResult.Unavailable("session_not_resident", "Reopen the Antigravity session before sending.", retryable: true);
        if (session.Saved.AuthMode == Personal
            && (SessionPersonInput.Current is not { } caller || !AllowsPersonalInput(session.Saved, caller)))
            return SessionInputDeliveryResult.Rejected("person_required", DirectRequired);
        if (input.Count == 0 || input.Any(part => part.Type != "text"))
            return SessionInputDeliveryResult.Rejected("unsupported_input", "Antigravity currently accepts text input.");
        var uid = messageUid ?? Guid.NewGuid().ToString("N");
        await session.Gate.WaitAsync();
        try
        {
            if (_store.ContainsInput(id, uid)) return SessionInputDeliveryResult.Accepted();
            var info = session.Saved.Info;
            if (info.Status == SessionStatus.Active) return SessionInputDeliveryResult.Busy();
            if (info.Status != SessionStatus.Idle)
                return SessionInputDeliveryResult.Unavailable("session_not_resident", "The Antigravity process has stopped.", retryable: true);
            var turn = new AntigravityTurn(id, uid, info.Unattended || SessionTurnQuestions.Disabled);
            info.Status = SessionStatus.Active;
            info.MessageCount++;
            info.ActiveTurnQuestionsDisabled = turn.Unattended;
            session.Saved = session.Saved with { PendingUid = uid };
            _store.Save(session.Saved, [new AiMessageSnapshot
            {
                Provider = Id, SessionId = id, Role = "user", EventType = "text",
                Content = displayContent ?? string.Join("\n", input.Select(part => part.Text)),
                MessageUid = uid, MessageId = uid, ProviderPartId = $"user:{uid}", AttachmentsJson = attachmentsJson,
                Timestamp = DateTimeOffset.UtcNow,
            }]);
            lock (session.StreamGate) session.Turn = turn;
            Updated(info);
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = session.Connection.RequestAsync("session/prompt", new
            {
                sessionId = info.ProviderSessionId, prompt = input.Select(part => new { type = "text", text = part.Text }).ToArray(),
            }, submitted: submitted);
            _ = FinishTurnAsync(session, turn, response);
            try { await submitted.Task.WaitAsync(RequestTimeout); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or TimeoutException)
            {
                CloseWithGate(session, SessionStopReasons.OrphanedOnRestart);
            }
            // The input receipt is durable even if the transport failed after admission. A
            // retry must never execute the same turn again with an uncertain native outcome.
            return SessionInputDeliveryResult.Accepted();
        }
        finally { session.Gate.Release(); }
    }

    private void OnUpdate(Session session, JsonElement parameters)
    {
        if (parameters.Text("sessionId") != session.Saved.Info.ProviderSessionId) return;
        var update = parameters.Field("update");
        lock (session.StreamGate)
        {
                        // Completed tool output goes through SuiteMirror's checkpoint publisher,
            // which writes and broadcasts the result with the same transcript stamp.
            if (session.Turn?.Apply(update) is { Type: not "tool_result" } stream)
                Emit(session.Saved.Info.Id, stream);
        }
    }

    private async Task FinishTurnAsync(Session session, AntigravityTurn turn, Task<JsonElement> response)
    {
        string? outcome;
        try { outcome = (await response).Text("stopReason"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            outcome = ex is AcpException ? "failed" : "disconnected";
        }

        await session.Gate.WaitAsync();
        try
        {
            var info = session.Saved.Info;
            if (session.Turn != turn) return;
            if (outcome == "disconnected")
            {
                CloseWithGate(session, SessionStopReasons.OrphanedOnRestart);
                return;
            }
            WithdrawPermissions(session);
            List<AiMessageSnapshot> parts;
            lock (session.StreamGate)
            {
                if (outcome is null or "failed") turn.Fail("Antigravity did not complete the turn.");
                parts = turn.Complete();
                session.Turn = null;
            }
            info.Status = SessionStatus.Idle;
            info.ActiveTurnQuestionsDisabled = false;
            info.LastTurnOutcome = outcome switch
            {
                "cancelled" => SessionTurnOutcomes.Interrupted,
                "failed" or null => SessionTurnOutcomes.Failed,
                _ => SessionTurnOutcomes.Completed,
            };
            info.LastTurnEndedAt = DateTimeOffset.UtcNow;
            info.LastTurnError = info.LastTurnOutcome == SessionTurnOutcomes.Failed ? "Antigravity did not complete the turn." : null;
            info.MessageCount += parts.Count;
            session.Saved = session.Saved with { PendingUid = null };
            _store.Save(session.Saved, parts);
            if (outcome is null or "failed")
                Emit(info.Id, new UnifiedStreamEvent { Type = "error", Content = "Antigravity did not complete the turn.", MessageId = $"{turn.Uid}:error", MessageUid = turn.Uid });
            else
                Emit(info.Id, new UnifiedStreamEvent { Type = "status", Content = outcome == "cancelled" ? "interrupted" : "idle", MessageUid = turn.Uid });
            Updated(info);
        }
        catch (Exception ex)
        {
            _log($"[Antigravity] Could not checkpoint a completed ACP turn ({ex.GetType().Name}).", null);
            CloseWithGate(session, SessionStopReasons.OrphanedOnRestart);
        }
        finally { session.Gate.Release(); }
    }

    public InterruptResult InterruptSession(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return InterruptResult.NotFound;
        if (session.Saved.Info.Status != SessionStatus.Active) return InterruptResult.NotActive;
        try
        {
            session.Connection.NotifyAsync("session/cancel", new { sessionId = session.Saved.Info.ProviderSessionId })
                .WaitAsync(RequestTimeout).GetAwaiter().GetResult();
            WithdrawPermissions(session, reply: true);
            return InterruptResult.Interrupted;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            return InterruptResult.Error;
        }
    }

    public Task StopSessionAsync(string sessionId) => CloseAsync(sessionId, SessionStopReasons.UserStopped);
    public Task ForceKillAsync(string sessionId) => CloseAsync(sessionId, SessionStopReasons.UserStopped);
    public Task ForceKillAsync(string sessionId, string stopReason) => CloseAsync(sessionId, stopReason);

    private async Task CloseAsync(string id, string reason)
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_sessions.TryGetValue(id, out var session))
            {
                await session.Gate.WaitAsync();
                try { CloseWithGate(session, reason); }
                finally { session.Gate.Release(); }
                return;
            }
            if (reason == SessionStopReasons.UserStopped && _store.Get(id) is { } saved
                && SessionStopReasons.IsAutoResumable(saved.Info.StopReason))
            {
                _store.Save(Stopped(saved, reason));
                _jobs.MarkCompleted(saved.Info.JobId!.Value);
                Updated(saved.Info);
                PluginEvent?.Invoke("session.ended", new { id, reason });
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task OnDisconnectedAsync(Session session)
    {
        await session.Gate.WaitAsync();
        try { CloseWithGate(session, SessionStopReasons.OrphanedOnRestart); }
        finally { session.Gate.Release(); }
    }

    private void CloseWithGate(Session session, string reason)
    {
        var info = session.Saved.Info;
        if (!_sessions.TryRemove(new KeyValuePair<string, Session>(info.Id, session))) return;
        WithdrawPermissions(session);
        List<AiMessageSnapshot> parts;
        lock (session.StreamGate)
        {
            session.Turn = null;
            parts = LostTurn(session.Saved);
        }
        if (info.Status == SessionStatus.Idle && reason != SessionStopReasons.OrphanedOnRestart)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                session.Connection.RequestAsync("session/close", new { sessionId = info.ProviderSessionId }, timeout.Token)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        }
        session.Connection.Dispose();
        session.Saved = Stopped(session.Saved, reason);
        info.MessageCount += parts.Count;
        _store.Save(session.Saved, parts);
        if (!SessionStopReasons.IsAutoResumable(reason))
        {
            _jobs.MarkCompleted(info.JobId!.Value);
            PluginEvent?.Invoke("session.ended", new { id = info.Id, reason });
        }
        Updated(info);
    }

    private static SavedSession Stopped(SavedSession saved, string reason)
    {
        saved.Info.Status = SessionStatus.Stopped;
        saved.Info.StopReason = reason;
        saved.Info.StoppedAt = DateTimeOffset.UtcNow;
        saved.Info.ActiveTurnQuestionsDisabled = false;
        return saved with { ProcessId = null, ProcessStarted = null, PendingUid = null };
    }

    private static List<AiMessageSnapshot> LostTurn(SavedSession saved)
    {
        if (saved.PendingUid is not { } uid) return [];
        var turn = new AntigravityTurn(saved.Info.Id, uid, saved.Info.Unattended);
        turn.Fail("The Antigravity process closed during this turn. Its input was retained.");
        return turn.Complete();
    }

    public async Task StopAllAsync()
    {
        foreach (var id in _sessions.Keys)
            await CloseAsync(id, SessionStopReasons.MaintenanceRestart);
    }

    public IReadOnlyList<UnifiedSessionInfo> GetResidentIdleSessions()
        => _sessions.Values.Select(session => session.Saved.Info).Where(info => info.Status == SessionStatus.Idle).ToArray();

    public async Task<bool> TryParkIdleSessionAsync(string id, string stopReason, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(id, out var session)) return false;
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.Saved.Info.Status != SessionStatus.Idle) return false;
            CloseWithGate(session, stopReason);
            return true;
        }
        finally { session.Gate.Release(); }
    }

    public List<UnifiedSessionInfo> GetSessions(int limit = 20, bool includeDismissed = false)
        => _store.List().Select(saved => saved.Info).Where(info => includeDismissed || !info.Dismissed).Take(limit).ToList();
    public UnifiedSessionInfo? GetSessionInfo(string sessionId)
        => _sessions.TryGetValue(sessionId, out var session) ? session.Saved.Info : _store.Get(sessionId)?.Info;
    public (UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History) GetSession(string sessionId)
        => (GetSessionInfo(sessionId), _store.History(sessionId));
    public (UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History) GetSessionByJobId(Guid jobId)
        => _store.Get(jobId) is { } saved ? GetSession(saved.Info.Id) : (null, []);
    public Dictionary<Guid, SessionStatus> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds)
        => jobIds.Distinct().Select(jobId => _store.Get(jobId)?.Info).OfType<UnifiedSessionInfo>()
            .ToDictionary(info => info.JobId!.Value, info => info.Status);

    public void DismissSession(string sessionId) => UpdateSession(sessionId, info => info.Dismissed = true);
    public bool RestoreSession(string sessionId) => UpdateSession(sessionId, info => info.Dismissed = false);
    public bool SetPermissionMode(string sessionId, string mode) => mode == "default" && GetSessionInfo(sessionId) is not null;
    public SessionAccessState? GetAccessState(string sessionId) => GetSessionInfo(sessionId) is { } info
        ? new SessionAccessState(info.AccessLevel, info.MaxAccessLevel, info.Unattended, info.AccessLevelBeforePlan, info.AccessLevelSource) : null;

    public bool SetAccessState(string sessionId, SessionAccessState state)
        => state.AccessLevel == SessionAccessLevels.Ask && UpdateSession(sessionId, info =>
        {
            info.AccessLevel = state.AccessLevel;
            info.Unattended = state.Unattended;
            info.MaxAccessLevel = state.MaxAccessLevel;
            info.AccessLevelBeforePlan = state.AccessLevelBeforePlan;
            info.AccessLevelSource = state.Source;
        });

    private bool UpdateSession(string id, Action<UnifiedSessionInfo> update)
    {
        _lifecycle.Wait();
        try
        {
            _sessions.TryGetValue(id, out var runtime);
            runtime?.Gate.Wait();
            try
            {
                var session = runtime?.Saved ?? _store.Get(id);
                if (session is null) return false;
                update(session.Info);
                _store.Save(session);
                Updated(session.Info);
                return true;
            }
            finally { runtime?.Gate.Release(); }
        }
        finally { _lifecycle.Release(); }
    }
}
