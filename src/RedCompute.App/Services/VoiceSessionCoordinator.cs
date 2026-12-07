using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public sealed record VoiceSessionSnapshot(
    string Id,
    string Provider,
    string Model,
    string Voice,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? ClosedAt,
    string DiscussionId,
    string AiSessionId,
    int DelegationCount,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record VoiceSessionAdmission(
    VoiceSessionSnapshot Session,
    string AnswerSdp);

public sealed record VoiceSessionStart(
    string OfferSdp,
    string Model,
    string Voice,
    string Instructions,
    string DiscussionId,
    string AiSessionId,
    JobProvenance Provenance,
    IReadOnlyList<VoiceHistoryMessage>? InitialHistory = null,
    string? CallbackAccessToken = null);

public enum VoiceBackendUpdateOutcome
{
    NotFound,
    Unsupported,
    Closed,
    Duplicate,
    Sent,
    Queued,
}

public sealed class VoiceSessionCoordinator : IVoiceCallAuthority
{
    private sealed record PendingDelegationUpdate(
        string DelegationId,
        bool MarksSpokenDelivery,
        string? PreviousActiveDelegationId,
        string? PreviousOpenDelegationId);

    private sealed record QueuedBackendUpdate(string UpdateId, string Mode, string Content);

    private sealed record PendingBackendUpdate(
        string UpdateId,
        bool MarksSpokenDelivery,
        string? PreviousActiveUpdateId,
        string? PreviousOpenUpdateId);

    private sealed class SessionState
    {
        public required string Id { get; init; }
        public required IVoiceSessionProvider Provider { get; init; }
        public required string ProviderName { get; init; }
        public required string Model { get; init; }
        public required string Voice { get; init; }
        public required string DiscussionId { get; init; }
        public required string AiSessionId { get; init; }
        public required JobProvenance Provenance { get; init; }
        public string? CallbackAccessToken { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset LastActivityAt { get; set; }
        public string ProviderSessionId { get; set; } = "";
        public string Status { get; set; } = "connecting";
        public DateTimeOffset? ConnectedAt { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public int DelegationCount { get; set; }
        public long UtteranceOrdinal { get; set; }
        public string? OpenRole { get; set; }
        public string? OpenDelegationId { get; set; }
        public string? ActiveSpokenDelegationId { get; set; }
        public string OpenText { get; set; } = "";
        public long? OpenStartMs { get; set; }
        public long? OpenEndMs { get; set; }
        public HashSet<string> SeenProviderEvents { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeenUpdates { get; } = new(StringComparer.Ordinal);
        public HashSet<string> CancelledDelegations { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PendingDelegationUpdate> PendingDelegationUpdates { get; } =
            new(StringComparer.Ordinal);
        // Unsolicited backend updates. Spoken ones wait for a quiet conversation; the
        // resulting speech is delivery of an existing canonical message, never a new turn.
        public HashSet<string> SeenBackendUpdates { get; } = new(StringComparer.Ordinal);
        public List<QueuedBackendUpdate> QueuedBackendUpdates { get; } = [];
        public Dictionary<string, PendingBackendUpdate> PendingBackendUpdates { get; } =
            new(StringComparer.Ordinal);
        public string? ActiveSpokenUpdateId { get; set; }
        public string? OpenUpdateId { get; set; }
        public DateTimeOffset? LastSpeechAt { get; set; }
        public long BackendUpdateOrdinal { get; set; }
        public bool BackendDeliveryScheduled { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TaskCompletionSource<bool>? CloseCompletion { get; set; }
        /// <summary>Cancelled once, when the session stops being open; capability calls made for it end with it.</summary>
        public CancellationTokenSource Ended { get; } = new();
        public int EndedRaised;
        /// <summary>The authorization handed to the provider; only this object opens ephemeral calls for the session.</summary>
        public required SessionCallAuthorization CallAuthorization { get; init; }
    }

    public event Action<string>? SessionEnded;

    /// <inheritdoc />
    public VoiceCallGrant? Authorize(VoiceCallAuthorization? authorization)
    {
        if (authorization is not SessionCallAuthorization issued
            || !_sessions.TryGetValue(issued.SessionId, out var state)
            || !ReferenceEquals(state.CallAuthorization, issued)
            || state.Status is not ("connecting" or "connected" or "degraded")
            || state.Ended.IsCancellationRequested)
            return null;
        return new VoiceCallGrant(state.Id, state.Provenance, state.Ended.Token);
    }

    /// <summary>Ends what was started for the session, once: its calls are cancelled and listeners told.</summary>
    private void EndSession(SessionState state)
    {
        if (Interlocked.Exchange(ref state.EndedRaised, 1) != 0) return;
        try { state.Ended.Cancel(); } catch (Exception ex) { _log($"[Voice] Ending {state.Id}: {ex.GetType().Name}", null); }
        try { SessionEnded?.Invoke(state.Id); } catch (Exception ex) { _log($"[Voice] Session end listener failed for {state.Id}: {ex.GetType().Name}", null); }
    }

    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly HttpClient _callbacks;
    private readonly Action<string, Guid?> _log;
    private readonly Uri _callbackUri;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _maxLifetime;
    private readonly TimeSpan _watchdogInterval;
    private readonly TimeSpan _speechQuietPeriod;
    private readonly Func<DateTimeOffset> _utcNow;

    public VoiceSessionCoordinator(HttpClient callbacks, Action<string, Guid?> log,
        string redLeafUrl, TimeSpan? idleTimeout = null, TimeSpan? maxLifetime = null,
        TimeSpan? watchdogInterval = null, Func<DateTimeOffset>? utcNow = null,
        TimeSpan? speechQuietPeriod = null)
    {
        // The provider exposes no speech start/stop events, only timed transcript deltas.
        // A spoken backend update waits until neither side has produced a delta (and no
        // spoken append is in flight) for this long, so it never talks over anyone.
        _speechQuietPeriod = speechQuietPeriod ?? TimeSpan.FromSeconds(2);
        if (_speechQuietPeriod < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(speechQuietPeriod));
        _callbacks = callbacks;
        _log = log;
        _callbackUri = new Uri(new Uri(redLeafUrl.TrimEnd('/') + "/"),
            "api/apps/nova/callbacks/voice-session");
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(1);
        _maxLifetime = maxLifetime ?? TimeSpan.FromMinutes(15);
        _watchdogInterval = watchdogInterval ?? TimeSpan.FromSeconds(5);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (_idleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        if (_maxLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxLifetime));
        if (_watchdogInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(watchdogInterval));
    }

    public async Task<VoiceSessionAdmission> CreateAsync(
        IVoiceSessionProvider provider,
        VoiceSessionStart request,
        CancellationToken ct)
    {
        PurgeClosedSessions();
        request.Provenance.ValidateForNewJob();
        var id = $"vs_{Guid.NewGuid():N}";
        var now = _utcNow();
        var state = new SessionState
        {
            Id = id,
            Provider = provider,
            ProviderName = provider.VoiceProviderId,
            Model = request.Model,
            Voice = request.Voice,
            DiscussionId = request.DiscussionId,
            AiSessionId = request.AiSessionId,
            Provenance = request.Provenance,
            CallbackAccessToken = request.CallbackAccessToken,
            CallAuthorization = new SessionCallAuthorization(id),
            CreatedAt = now,
            LastActivityAt = now,
        };
        if (!_sessions.TryAdd(id, state)) throw new InvalidOperationException("Voice session identity collision");

        try
        {
            var created = await provider.CreateVoiceSessionAsync(new(
                id, request.OfferSdp, request.Model, request.Voice,
                request.Instructions, request.Provenance, request.InitialHistory)
                { CallAuthorization = state.CallAuthorization },
                evt => HandleProviderEventAsync(state, evt), ct);
            state.ProviderSessionId = created.ProviderSessionId;
            _ = DetachedWork.Start(() => WatchSessionLifetimeAsync(state));
            return new(Snapshot(state), created.AnswerSdp);
        }
        catch
        {
            state.Status = "error";
            state.ClosedAt = DateTimeOffset.UtcNow;
            EndSession(state);
            throw;
        }
    }

    public VoiceSessionSnapshot? Get(string id, string? userId, bool trustedInfrastructure = false)
        => _sessions.TryGetValue(id, out var state) && CanAccess(state, userId, trustedInfrastructure)
            ? Snapshot(state) : null;

    public async Task<bool> UpdateDelegationAsync(string id, string delegationId,
        VoiceDelegationUpdate update, string? userId, bool trustedInfrastructure,
        CancellationToken ct)
    {
        if (!_sessions.TryGetValue(id, out var state) || !CanAccess(state, userId, trustedInfrastructure))
            return false;
        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.CancelledDelegations.Contains(delegationId)) return true;
            if (!state.SeenUpdates.Add(update.EventId)) return true;
            var marksSpokenDelivery = update.Kind is "commentary" or "failed";
            var previousActiveDelegationId = state.ActiveSpokenDelegationId;
            var previousOpenDelegationId = state.OpenDelegationId;
            try
            {
                if (marksSpokenDelivery)
                {
                    // Commentary can arrive while GPT-Live already has an assistant
                    // transcript open (for example, "let me check..."). Mark that
                    // whole delivery window before sending the verified result. A
                    // one-shot queue loses the correlation as soon as speech spans
                    // more than one provider segment.
                    state.ActiveSpokenDelegationId = delegationId;
                    if (state.OpenRole == "assistant" && state.OpenDelegationId is null)
                        state.OpenDelegationId = delegationId;
                }
                state.PendingDelegationUpdates[update.EventId] = new(
                    delegationId, marksSpokenDelivery,
                    previousActiveDelegationId, previousOpenDelegationId);
                await state.Provider.SendDelegationUpdateAsync(
                    state.ProviderSessionId, delegationId, update, ct);
                state.LastActivityAt = _utcNow();
                if (marksSpokenDelivery) state.LastSpeechAt = state.LastActivityAt;
            }
            catch
            {
                state.PendingDelegationUpdates.Remove(update.EventId);
                if (marksSpokenDelivery)
                {
                    if (string.Equals(state.ActiveSpokenDelegationId, delegationId, StringComparison.Ordinal))
                        state.ActiveSpokenDelegationId = previousActiveDelegationId;
                    if (string.Equals(state.OpenDelegationId, delegationId, StringComparison.Ordinal))
                        state.OpenDelegationId = previousOpenDelegationId;
                }
                state.SeenUpdates.Remove(update.EventId);
                throw;
            }
            return true;
        }
        finally { state.Gate.Release(); }
    }

    /// <summary>
    /// Accepts one unsolicited backend update, idempotent by <paramref name="updateId"/>.
    /// Context is appended at once unless earlier updates are still queued (order is kept).
    /// Speech is queued while anyone is speaking and delivered after the conversation is
    /// quiet; when several spoken updates are waiting only the newest is spoken and the
    /// older ones become context.
    /// </summary>
    public async Task<VoiceBackendUpdateOutcome> UpdateBackendAsync(string id, string updateId,
        string mode, string content, string? userId, bool trustedInfrastructure,
        CancellationToken ct)
    {
        if (!VoiceBackendUpdateModes.IsKnown(mode))
            throw new ArgumentException("mode must be speak or context", nameof(mode));
        if (!_sessions.TryGetValue(id, out var state) || !CanAccess(state, userId, trustedInfrastructure))
            return VoiceBackendUpdateOutcome.NotFound;
        if (!state.Provider.SupportsBackendUpdates) return VoiceBackendUpdateOutcome.Unsupported;

        var scheduleDelivery = false;
        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.Status is "closing" or "closed" or "error") return VoiceBackendUpdateOutcome.Closed;
            if (!state.SeenBackendUpdates.Add(updateId)) return VoiceBackendUpdateOutcome.Duplicate;

            var update = new QueuedBackendUpdate(updateId, mode, content);
            if (state.QueuedBackendUpdates.Count == 0
                && (mode == VoiceBackendUpdateModes.Context || !IsSpeechBusy(state, _utcNow())))
            {
                try { await SendBackendUpdateAsync(state, update, ct); }
                catch
                {
                    state.SeenBackendUpdates.Remove(updateId);
                    throw;
                }
                return VoiceBackendUpdateOutcome.Sent;
            }

            state.QueuedBackendUpdates.Add(update);
            if (!state.BackendDeliveryScheduled)
            {
                state.BackendDeliveryScheduled = true;
                scheduleDelivery = true;
            }
        }
        finally { state.Gate.Release(); }

        if (scheduleDelivery) _ = RunBackendDeliveryAsync(state);
        return VoiceBackendUpdateOutcome.Queued;
    }

    private bool IsSpeechBusy(SessionState state, DateTimeOffset now)
        => state.LastSpeechAt is { } lastSpeech && now - lastSpeech < _speechQuietPeriod;

    private async Task RunBackendDeliveryAsync(SessionState state)
    {
        try
        {
            while (true)
            {
                TimeSpan wait;
                await state.Gate.WaitAsync();
                try
                {
                    if (state.Status is "closing" or "closed" or "error" || state.QueuedBackendUpdates.Count == 0)
                    {
                        state.QueuedBackendUpdates.Clear();
                        state.BackendDeliveryScheduled = false;
                        return;
                    }
                    var now = _utcNow();
                    if (!IsSpeechBusy(state, now))
                    {
                        await DeliverQueuedBackendUpdatesAsync(state);
                        state.BackendDeliveryScheduled = false;
                        return;
                    }
                    wait = _speechQuietPeriod - (now - state.LastSpeechAt!.Value);
                }
                finally { state.Gate.Release(); }
                await Task.Delay(wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait);
            }
        }
        catch (Exception ex)
        {
            _log($"[Voice] Backend update delivery failed for {state.Id}: {ex.Message}", null);
            await state.Gate.WaitAsync();
            try { state.BackendDeliveryScheduled = false; }
            finally { state.Gate.Release(); }
        }
    }

    internal async Task<int> DeliverQueuedBackendUpdatesAsync(string id)
    {
        if (!_sessions.TryGetValue(id, out var state)) return 0;
        await state.Gate.WaitAsync();
        try { return await DeliverQueuedBackendUpdatesAsync(state); }
        finally { state.Gate.Release(); }
    }

    // Caller holds the gate.
    private async Task<int> DeliverQueuedBackendUpdatesAsync(SessionState state)
    {
        var queued = state.QueuedBackendUpdates.ToList();
        state.QueuedBackendUpdates.Clear();
        var lastSpeech = queued.FindLastIndex(update => update.Mode == VoiceBackendUpdateModes.Speak);
        for (var index = 0; index < queued.Count; index++)
        {
            var update = queued[index];
            if (update.Mode == VoiceBackendUpdateModes.Speak && index != lastSpeech)
                update = update with { Mode = VoiceBackendUpdateModes.Context };
            try { await SendBackendUpdateAsync(state, update, CancellationToken.None); }
            catch (Exception ex)
            {
                state.SeenBackendUpdates.Remove(update.UpdateId);
                _log($"[Voice] Backend update {update.Mode} failed for {state.Id}: {ex.Message}", null);
            }
        }
        return queued.Count;
    }

    // Caller holds the gate.
    private async Task SendBackendUpdateAsync(SessionState state, QueuedBackendUpdate update,
        CancellationToken ct)
    {
        var speaks = update.Mode == VoiceBackendUpdateModes.Speak;
        var previousActiveUpdateId = state.ActiveSpokenUpdateId;
        var previousOpenUpdateId = state.OpenUpdateId;
        var eventId = $"upd_{state.Id}_{++state.BackendUpdateOrdinal}";
        if (speaks)
        {
            // Whatever GPT-Live said before this point is its own finished utterance. Close
            // it so the speech this update causes is correlated on its own and is not
            // persisted as a second assistant answer.
            if (state.OpenRole == "assistant")
                await FlushUtteranceAsync(state, "backend_update", null, CancellationToken.None);
            state.ActiveSpokenUpdateId = update.UpdateId;
        }
        state.PendingBackendUpdates[eventId] = new(update.UpdateId, speaks,
            previousActiveUpdateId, previousOpenUpdateId);
        try
        {
            await state.Provider.SendBackendUpdateAsync(state.ProviderSessionId,
                new VoiceBackendUpdate(eventId, update.UpdateId, update.Mode, update.Content), ct);
            state.LastActivityAt = _utcNow();
            if (speaks) state.LastSpeechAt = state.LastActivityAt;
        }
        catch
        {
            state.PendingBackendUpdates.Remove(eventId);
            if (speaks) RestoreSpokenUpdate(state, update.UpdateId, previousActiveUpdateId, previousOpenUpdateId);
            throw;
        }
    }

    private static void RestoreSpokenUpdate(SessionState state, string updateId,
        string? previousActiveUpdateId, string? previousOpenUpdateId)
    {
        if (string.Equals(state.ActiveSpokenUpdateId, updateId, StringComparison.Ordinal))
            state.ActiveSpokenUpdateId = previousActiveUpdateId;
        if (string.Equals(state.OpenUpdateId, updateId, StringComparison.Ordinal))
            state.OpenUpdateId = previousOpenUpdateId;
    }

    public async Task<bool> CloseAsync(string id, string? userId, bool trustedInfrastructure,
        CancellationToken ct)
    {
        if (!_sessions.TryGetValue(id, out var state) || !CanAccess(state, userId, trustedInfrastructure))
            return false;
        string? providerSessionId = null;
        Task<bool>? existingClose = null;
        TaskCompletionSource<bool>? ownedClose = null;
        await state.Gate.WaitAsync(ct);
        try
        {
            if (state.Status == "closed") return true;
            if (state.Status == "closing")
            {
                existingClose = state.CloseCompletion?.Task;
            }
            else
            {
                state.Status = "closing";
                EndSession(state);
                ownedClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
                state.CloseCompletion = ownedClose;
                await FlushUtteranceAsync(state, reason: "close", delegationId: null, ct);
                providerSessionId = state.ProviderSessionId;
            }
        }
        finally { state.Gate.Release(); }

        if (existingClose is not null)
            return await existingClose.WaitAsync(ct);

        try
        {
            if (!string.IsNullOrWhiteSpace(providerSessionId))
                await state.Provider.CloseVoiceSessionAsync(providerSessionId, ct);

            await state.Gate.WaitAsync(ct);
            try
            {
                state.Status = "closed";
                state.ClosedAt ??= DateTimeOffset.UtcNow;
            }
            finally { state.Gate.Release(); }
            ownedClose!.TrySetResult(true);
            return true;
        }
        catch (Exception ex)
        {
            ownedClose!.TrySetException(ex);
            throw;
        }
    }

    public async Task StopAllAsync(CancellationToken ct)
    {
        foreach (var state in _sessions.Values)
        {
            try { await CloseAsync(state.Id, null, trustedInfrastructure: true, ct); }
            catch { }
        }
    }

    private async Task HandleProviderEventAsync(SessionState state, VoiceProviderEvent evt)
    {
        await state.Gate.WaitAsync();
        try
        {
            if (evt.EventId is { Length: > 0 } && !state.SeenProviderEvents.Add(evt.EventId)) return;
            if (evt.Type is "session.started" or "session.input_transcript.delta"
                or "session.output_transcript.delta" or "session.delegation.created"
                or "session.delegation.update.accepted")
                state.LastActivityAt = _utcNow();
            if (evt.Type is "session.input_transcript.delta" or "session.output_transcript.delta")
                state.LastSpeechAt = state.LastActivityAt;
            switch (evt.Type)
            {
                case "session.started":
                    state.Status = "connected";
                    state.ConnectedAt ??= DateTimeOffset.UtcNow;
                    await NotifyAsync(state, "voice.session.started", evt.EventId ?? $"started:{state.Id}",
                        new { }, CancellationToken.None);
                    break;
                case "session.input_transcript.delta":
                    await AppendTranscriptAsync(state, "user", evt, CancellationToken.None);
                    break;
                case "session.output_transcript.delta":
                    await AppendTranscriptAsync(state, "assistant", evt, CancellationToken.None);
                    break;
                case "session.delegation.created":
                    if (string.IsNullOrWhiteSpace(evt.DelegationId)) break;
                    state.DelegationCount++;
                    await FlushUtteranceAsync(state, "delegation", evt.DelegationId, CancellationToken.None);
                    await NotifyAsync(state, "voice.delegation.created",
                        evt.EventId ?? $"delegation:{evt.DelegationId}", new
                        {
                            delegationId = evt.DelegationId,
                            offsetMs = evt.OffsetMs,
                        }, CancellationToken.None);
                    break;
                case "session.delegation.cancelled":
                    if (string.IsNullOrWhiteSpace(evt.DelegationId)
                        || !state.CancelledDelegations.Add(evt.DelegationId)) break;
                    if (state.OpenRole == "assistant" && state.OpenDelegationId == evt.DelegationId)
                        await FlushUtteranceAsync(state, "interrupted", null, CancellationToken.None);
                    if (state.ActiveSpokenDelegationId == evt.DelegationId)
                        state.ActiveSpokenDelegationId = null;
                    await NotifyAsync(state, "voice.delegation.cancelled",
                        evt.EventId ?? $"cancelled:{evt.DelegationId}",
                        new { delegationId = evt.DelegationId }, CancellationToken.None);
                    break;
                case "session.delegation.update.accepted":
                    if (!string.IsNullOrWhiteSpace(evt.ClientEventId))
                    {
                        state.PendingDelegationUpdates.Remove(evt.ClientEventId);
                        state.PendingBackendUpdates.Remove(evt.ClientEventId);
                    }
                    break;
                case "session.closed":
                    await FlushUtteranceAsync(state, "provider_close", null, CancellationToken.None);
                    state.Status = "closed";
                    state.ClosedAt ??= DateTimeOffset.UtcNow;
                    EndSession(state);
                    await NotifyAsync(state, "voice.session.closed", evt.EventId ?? $"closed:{state.Id}",
                        new { reason = state.ErrorCode ?? "provider_closed" }, CancellationToken.None);
                    state.CloseCompletion?.TrySetResult(true);
                    break;
                case "error":
                    if (!string.IsNullOrWhiteSpace(evt.ClientEventId)
                        && state.PendingDelegationUpdates.Remove(evt.ClientEventId, out var rejected))
                    {
                        state.SeenUpdates.Remove(evt.ClientEventId);
                        if (rejected.MarksSpokenDelivery)
                        {
                            if (string.Equals(state.ActiveSpokenDelegationId,
                                    rejected.DelegationId, StringComparison.Ordinal))
                                state.ActiveSpokenDelegationId = rejected.PreviousActiveDelegationId;
                            if (string.Equals(state.OpenDelegationId,
                                    rejected.DelegationId, StringComparison.Ordinal))
                                state.OpenDelegationId = rejected.PreviousOpenDelegationId;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(evt.ClientEventId)
                        && state.PendingBackendUpdates.Remove(evt.ClientEventId, out var rejectedUpdate))
                    {
                        state.SeenBackendUpdates.Remove(rejectedUpdate.UpdateId);
                        if (rejectedUpdate.MarksSpokenDelivery)
                            RestoreSpokenUpdate(state, rejectedUpdate.UpdateId,
                                rejectedUpdate.PreviousActiveUpdateId, rejectedUpdate.PreviousOpenUpdateId);
                    }
                    state.Status = "degraded";
                    state.ErrorCode = evt.ErrorCode ?? "provider_error";
                    state.ErrorMessage = evt.ErrorMessage ?? "Voice provider error";
                    await NotifyAsync(state, "voice.session.error", evt.EventId ?? $"error:{Guid.NewGuid():N}",
                        new { errorCode = state.ErrorCode, errorMessage = state.ErrorMessage }, CancellationToken.None);
                    break;
            }
        }
        finally { state.Gate.Release(); }
    }

    private async Task AppendTranscriptAsync(SessionState state, string role,
        VoiceProviderEvent evt, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(evt.Delta)) return;
        if (state.OpenRole is not null && !string.Equals(state.OpenRole, role, StringComparison.Ordinal))
        {
            await FlushUtteranceAsync(state, "speaker_change", null, ct);
            if (role == "user")
            {
                state.ActiveSpokenDelegationId = null;
                state.ActiveSpokenUpdateId = null;
            }
        }
        if (state.OpenRole is null)
        {
            state.OpenDelegationId = role == "assistant"
                ? state.ActiveSpokenDelegationId : null;
            state.OpenUpdateId = role == "assistant"
                ? state.ActiveSpokenUpdateId : null;
        }
        state.OpenRole = role;
        state.OpenText += evt.Delta;
        state.OpenStartMs = state.OpenStartMs is null ? evt.StartMs
            : evt.StartMs is null ? state.OpenStartMs : Math.Min(state.OpenStartMs.Value, evt.StartMs.Value);
        state.OpenEndMs = state.OpenEndMs is null ? evt.EndMs
            : evt.EndMs is null ? state.OpenEndMs : Math.Max(state.OpenEndMs.Value, evt.EndMs.Value);
    }

    private async Task FlushUtteranceAsync(SessionState state, string reason,
        string? delegationId, CancellationToken ct)
    {
        var content = state.OpenText;
        var role = state.OpenRole;
        var startMs = state.OpenStartMs;
        var endMs = state.OpenEndMs;
        var spokenDelegationId = state.OpenDelegationId;
        var spokenUpdateId = state.OpenUpdateId;
        state.OpenRole = null;
        state.OpenDelegationId = null;
        state.OpenUpdateId = null;
        state.OpenText = "";
        state.OpenStartMs = null;
        state.OpenEndMs = null;
        if (string.IsNullOrWhiteSpace(content) || role is null) return;

        var ordinal = ++state.UtteranceOrdinal;
        var correlatedDelegationId = role == "assistant" ? spokenDelegationId : delegationId;
        var messageUid = correlatedDelegationId is not null && role == "user"
            ? $"voice:{state.Id}:{correlatedDelegationId}:user"
            : $"voice:{state.Id}:{ordinal}:{role}";
        await NotifyAsync(state, "voice.utterance.finalized",
            $"utterance:{state.Id}:{ordinal}", new
            {
                role,
                content,
                messageUid,
                startMs,
                endMs,
                reason,
                delegationId = correlatedDelegationId,
                // Spoken delivery of an unsolicited backend update: like a delegated
                // result, the canonical message already exists and must not be duplicated.
                updateId = role == "assistant" ? spokenUpdateId : null,
            }, ct);
    }

    private async Task NotifyAsync(SessionState state, string type, string eventId,
        object data, CancellationToken ct)
    {
        var body = new
        {
            type,
            eventId,
            voiceSessionId = state.Id,
            providerSessionId = state.ProviderSessionId,
            discussionId = state.DiscussionId,
            aiSessionId = state.AiSessionId,
            provider = state.ProviderName,
            data,
        };
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _callbackUri)
                {
                    Content = JsonContent.Create(body),
                };
                if (!string.IsNullOrWhiteSpace(state.CallbackAccessToken))
                    request.Headers.TryAddWithoutValidation(
                        "Authorization", $"Bearer {state.CallbackAccessToken}");
                using var response = await _callbacks.SendAsync(request, ct);
                if (response.IsSuccessStatusCode) return;
                _log($"[Voice] Nova callback {type} failed with HTTP {(int)response.StatusCode} (attempt {attempt})", null);
            }
            catch (Exception ex) when (attempt < 3)
            {
                _log($"[Voice] Nova callback {type} failed (attempt {attempt}): {ex.Message}", null);
            }
            if (attempt < 3) await Task.Delay(250 * attempt, ct);
        }
        _log($"[Voice] Nova callback {type} exhausted retries for {state.Id}", null);
    }

    private static bool CanAccess(SessionState state, string? userId, bool trustedInfrastructure)
        => trustedInfrastructure
            || (!string.IsNullOrWhiteSpace(state.Provenance.OnBehalfOf.Id)
                && string.Equals(state.Provenance.OnBehalfOf.Id, userId, StringComparison.Ordinal));

    private void PurgeClosedSessions()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(6);
        foreach (var entry in _sessions)
            if (entry.Value.ClosedAt is { } closedAt && closedAt < cutoff)
                _sessions.TryRemove(entry.Key, out _);
    }

    private async Task WatchSessionLifetimeAsync(SessionState state)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_watchdogInterval);
                if (await ExpireIfInactiveAsync(state, _utcNow())) return;
            }
        }
        catch (Exception ex)
        {
            _log($"[Voice] Session watchdog failed for {state.Id}: {ex.Message}", null);
            try { await CloseAsync(state.Id, null, trustedInfrastructure: true, CancellationToken.None); }
            catch { }
        }
    }

    internal async Task<bool> ExpireIfInactiveAsync(string id, DateTimeOffset now)
        => _sessions.TryGetValue(id, out var state) && await ExpireIfInactiveAsync(state, now);

    private async Task<bool> ExpireIfInactiveAsync(SessionState state, DateTimeOffset now)
    {
        string? reason = null;
        await state.Gate.WaitAsync();
        try
        {
            if (state.Status is "closed" or "closing" or "error") return true;
            if (now - state.CreatedAt >= _maxLifetime) reason = "max_lifetime";
            else if (now - state.LastActivityAt >= _idleTimeout) reason = "idle_timeout";
            if (reason is null) return false;
            state.ErrorCode = reason;
            state.ErrorMessage = reason == "idle_timeout"
                ? "Voice session closed after one minute without activity"
                : "Voice session reached its fifteen-minute safety limit";
        }
        finally { state.Gate.Release(); }

        _log($"[Voice] Closing {state.Id} due to {reason}", null);
        try
        {
            await CloseAsync(state.Id, null, trustedInfrastructure: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log($"[Voice] Safety close failed for {state.Id}: {ex.Message}", null);
        }
        return true;
    }

    private static VoiceSessionSnapshot Snapshot(SessionState state) => new(
        state.Id, state.ProviderName, state.Model, state.Voice, state.Status,
        state.CreatedAt, state.ConnectedAt, state.ClosedAt,
        state.DiscussionId, state.AiSessionId, state.DelegationCount,
        state.ErrorCode, state.ErrorMessage);
}
