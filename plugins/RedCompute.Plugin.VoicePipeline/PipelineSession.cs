using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>What the pipeline counted, for tests and measures. Numbers only.</summary>
internal sealed record PipelineMetrics(int Delegations, int Interrupts, int StaleUpdatesIgnored, int SentencesSpoken,
    int SpeechFailures, int TranscriptionFailures, int RateLimited, bool Closed);

/// <summary>
/// One voice session of the pipeline: the user's turns, detected on the energy of the microphone, are transcribed
/// (STT), sent to Nova as a delegation, and Nova's replies are said (TTS) a sentence at a time.
/// <para>
/// Rules that keep it safe inside RedCompute's process and its coordinator:
/// every event goes through one queue and one pump (<c>onEvent</c> is awaited by the pump only, never by a caller, so
/// <see cref="OnDelegationUpdate"/> returns at once while the coordinator holds its gate); every background task goes
/// through <see cref="Safe"/> and a failure closes the session with an <c>error</c> event; closing is idempotent.
/// </para>
/// </summary>
internal sealed class PipelineSession
{
    private enum ItemKind { Filler, Spoken }

    private sealed class SpeechItem
    {
        public required ItemKind Kind { get; init; }
        public required IReadOnlyList<string> Sentences { get; init; }
        /// <summary>Whether each sentence said is reported as <c>session.output_transcript.delta</c> (a filler is audio only).</summary>
        public required bool Delta { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required int Epoch { get; init; }
        public Task<short[]?>? Precomputed { get; init; }
    }

    private sealed class Delegation
    {
        public required string Id { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public volatile bool Answered;
        public bool FillerSpoken, ThinkingSpoken;
    }

    private sealed class TtsFailure(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    private static readonly HashSet<string> FatalCodes = new(StringComparer.Ordinal)
    {
        EphemeralErrorCodes.SessionNotAuthorized, EphemeralErrorCodes.CapabilityNotAllowed,
        EphemeralErrorCodes.ProviderNotFound, EphemeralErrorCodes.ProviderNotSupported, EphemeralErrorCodes.ValidationFailed,
    };

    private readonly string _id;
    private readonly VoicePipelineSettings _settings;
    private readonly IVoicePeer _peer;
    private readonly SpeechCapabilities _speech;
    private readonly Func<VoiceProviderEvent, Task> _onEvent;
    private readonly Action<string> _log;
    private readonly Action<string, string, DateTimeOffset>? _trace;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _life = new();
    private readonly Channel<VoiceProviderEvent> _events = Channel.CreateUnbounded<VoiceProviderEvent>(new() { SingleReader = true });
    private readonly Channel<short[]> _rx = Channel.CreateBounded<short[]>(new BoundedChannelOptions(150) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<TurnJob> _turns = Channel.CreateBounded<TurnJob>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<SpeechItem> _speechQueue = Channel.CreateUnbounded<SpeechItem>(new() { SingleReader = true });
    private readonly Channel<(string DelegationId, VoiceDelegationUpdate Update)> _updates = Channel.CreateUnbounded<(string, VoiceDelegationUpdate)>(new() { SingleReader = true });
    private readonly TurnDetector _detector;
    private readonly object _state = new();
    private readonly List<SpeechItem> _fillers = new();
    private readonly Queue<long> _delegationTimes = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _tasks = new();
    private Task _pump = Task.CompletedTask;
    private Task<short[]?>? _waitAudio;
    private volatile bool _fillerAudioQueued;
    // One barge-in per stretch of speech: the voice stays "speaking" for a few frames after the cut (the item unwinds), and the
    // user's voice goes on, so without the latch every frame would interrupt again. Re-armed when an item starts to play.
    private int _bargeInLatch;
    private Delegation? _active;
    private SpeechItem? _current;
    private string? _pendingBackendSpeak;
    private int _seq, _delegationSeq, _epoch, _busy, _queuedItems, _turnBusy, _closeStarted;
    private int _sttFailStreak, _ttsFailStreak;
    private long _audioFrames, _gateUntilMs = -1, _lastRateLimitedMs = -1_000_000;
    private DateTimeOffset _lastVoiced;
    private int _delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures, _rateLimited;

    private sealed record TurnJob(DetectedTurn Turn, long StartMs, long EndMs, DateTimeOffset LastVoicedAt);

    public PipelineSession(string id, VoicePipelineSettings settings, IVoicePeer peer, SpeechCapabilities speech,
        Func<VoiceProviderEvent, Task> onEvent, Action<string> log, Action<string, string, DateTimeOffset>? trace = null)
    {
        _id = id;
        _settings = settings;
        _peer = peer;
        _speech = speech;
        _onEvent = onEvent;
        _log = log;
        _trace = trace;
        _detector = new TurnDetector
        {
            ThresholdDbfs = settings.VadThresholdDbfs, HoldMs = settings.VadHoldMs, SilenceMs = settings.SilenceMs,
            MinSpeechMs = settings.MinSpeechMs, MaxTurnMs = settings.MaxTurnMs,
        };
        peer.OnAudioFrame = frame => _rx.Writer.TryWrite(frame);
        peer.OnOpened = () => Safe.Run(HandleOpened, log);
        peer.OnFailed = code => _ = Safe.RunAsync(() => FailAsync(code, "The voice connection was lost"), log);
        peer.Playback.PlaybackStarted = () => Mark("first_audio_frame");
    }

    public string Id => _id;
    public Task Closed => _closed.Task;
    public bool IsClosing => Volatile.Read(ref _closeStarted) != 0;

    public PipelineMetrics Metrics => new(_delegations, _interrupts, _stale, _sentences, _speechFailures, _sttFailures,
        _rateLimited, _closed.Task.IsCompleted);

    private void Mark(string name) { try { _trace?.Invoke(_id, name, DateTimeOffset.UtcNow); } catch { } }

    // ---- life ----

    public void Start()
    {
        _pump = Run("events", PumpAsync);
        _tasks.Add(Run("rx", RxLoopAsync));
        _tasks.Add(Run("turns", TurnLoopAsync));
        _tasks.Add(Run("speech", SpeechLoopAsync));
        _tasks.Add(Run("updates", UpdateLoopAsync));
        _tasks.Add(Run("backend", BackendLoopAsync));
        _tasks.Add(Run("limits", LimitsAsync));
    }

    private Task Run(string name, Func<Task> body) => DetachedWork.Start(async () =>
    {
        try { await body().ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log($"[voice-pipeline] {_id}: task {name} failed ({ex.GetType().Name})");
            if (!IsClosing) _ = Safe.RunAsync(() => FailAsync("internal_error", "The voice pipeline failed"), _log);
        }
    });

    private void HandleOpened()
    {
        if (!_opened.TrySetResult()) return;
        Emit("session.started");
        // Warm the voice: the waiting phrase is synthesized now, so it costs nothing when it is needed.
        var wait = _settings.WaitPhrase;
        _waitAudio = Task.Run(async () =>
        {
            try { return await SynthesizeAsync(wait, _life.Token).ConfigureAwait(false); }
            catch { return null; }
        });
    }

    private async Task LimitsAsync()
    {
        var connect = Task.Delay(_settings.ConnectTimeoutMs, _life.Token);
        var first = await Task.WhenAny(connect, _opened.Task);
        if (_life.IsCancellationRequested) return;
        if (first == connect && !_opened.Task.IsCompleted)
        {
            await FailAsync("connect_timeout", "The voice connection did not open");
            return;
        }
        await Task.Delay(TimeSpan.FromMinutes(_settings.MaxSessionMinutes), _life.Token);
        await CloseAsync(); // the end of life, not an error
    }

    // ---- events ----

    private void Emit(string type, string? delta = null, long? startMs = null, long? endMs = null, string? delegationId = null,
        long? offsetMs = null, string? errorCode = null, string? errorMessage = null, string? clientEventId = null)
    {
        var evt = new VoiceProviderEvent(type, $"{_id}-{Interlocked.Increment(ref _seq)}", delta, startMs, endMs, delegationId,
            offsetMs, errorCode, errorMessage, clientEventId);
        _events.Writer.TryWrite(evt);
    }

    private async Task PumpAsync()
    {
        await foreach (var evt in _events.Reader.ReadAllAsync())
        {
            Safe.Run(() => _peer.SendText(Serialize(evt)), _log);
            try { await _onEvent(evt).ConfigureAwait(false); }
            catch (Exception ex) { _log($"[voice-pipeline] {_id}: the host refused {evt.Type} ({ex.GetType().Name})"); }
        }
    }

    /// <summary>The event as the browser reads it on the data channel: the GPT-Live shapes.</summary>
    internal static string Serialize(VoiceProviderEvent evt)
    {
        var fields = new Dictionary<string, object?> { ["type"] = evt.Type, ["event_id"] = evt.EventId };
        switch (evt.Type)
        {
            case "session.input_transcript.delta":
            case "session.output_transcript.delta":
                fields["delta"] = evt.Delta;
                if (evt.StartMs is { } s) fields["start_ms"] = s;
                if (evt.EndMs is { } e) fields["end_ms"] = e;
                break;
            case "session.delegation.created":
                fields["delegation"] = new { id = evt.DelegationId };
                if (evt.OffsetMs is { } o) fields["offset_ms"] = o;
                break;
            case "session.delegation.update.accepted":
                fields["client_event_id"] = evt.ClientEventId;
                break;
            case "error":
                fields["error"] = new { code = evt.ErrorCode, message = evt.ErrorMessage, client_event_id = evt.ClientEventId };
                break;
        }
        return JsonSerializer.Serialize(fields);
    }

    // ---- closing ----

    /// <summary>Idempotent: a second call waits for the first.</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
        {
            try { await _closed.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch (TimeoutException) { }
            return;
        }
        try
        {
            bool channelOpen = _opened.Task.IsCompleted;
            Emit("session.closed");
            _events.Writer.TryComplete();
            try { _life.Cancel(); } catch (ObjectDisposedException) { }
            _peer.Playback.Clear();
            // The pump delivers session.closed to the coordinator and to the browser; do not wait for a stuck host forever.
            await Task.WhenAny(_pump, Task.Delay(3000)).ConfigureAwait(false);
            if (channelOpen) await Task.Delay(100).ConfigureAwait(false); // let the last message leave the data channel
            Safe.Run(_peer.Dispose, _log);
            await Task.WhenAny(Task.WhenAll(_tasks), Task.Delay(2000)).ConfigureAwait(false);
        }
        catch (Exception ex) { _log($"[voice-pipeline] {_id}: closing failed ({ex.GetType().Name})"); }
        finally { _closed.TrySetResult(); }
    }

    /// <summary>An error closes the session: an <c>error</c> event, then <c>session.closed</c>.</summary>
    private async Task FailAsync(string code, string message)
    {
        if (!IsClosing) Emit("error", errorCode: code, errorMessage: message);
        await CloseAsync().ConfigureAwait(false);
    }

    // ---- the user's voice ----

    private async Task RxLoopAsync()
    {
        bool gated = false;
        await foreach (var frame in _rx.Reader.ReadAllAsync(_life.Token))
        {
            _audioFrames++;
            bool speaking = IsSpeaking();
            if (!_settings.FullDuplex)
            {
                // Half-duplex: no echo cancellation is assumed, so the provider does not listen while it speaks.
                long now = _clock.ElapsedMilliseconds;
                if (speaking) _gateUntilMs = now + _settings.HalfDuplexTailMs;
                if (speaking || now < _gateUntilMs)
                {
                    if (!gated) { _detector.Reset(); gated = true; }
                    continue;
                }
                gated = false;
            }
            var turn = _detector.Feed(frame);
            if (_detector.LastFrameVoiced) _lastVoiced = DateTimeOffset.UtcNow;
            bool waitingForNova;
            lock (_state) waitingForNova = _active is { Answered: false };
            if (_settings.FullDuplex && (speaking || waitingForNova)
                && _detector.ConsecutiveVoicedMs >= _settings.BargeInMs
                && Interlocked.CompareExchange(ref _bargeInLatch, 1, 0) == 0)
                Interrupt("barge_in");
            if (turn is null) continue;
            long endMs = _audioFrames * TurnDetector.FrameMs;
            long startMs = Math.Max(0, endMs - _settings.SilenceMs - turn.DurationMs);
            Mark("turn_detected");
            _turns.Writer.TryWrite(new TurnJob(turn, startMs, startMs + turn.DurationMs, _lastVoiced));
        }
    }

    private bool IsSpeaking()
        => Volatile.Read(ref _busy) > 0 || Volatile.Read(ref _queuedItems) > 0 || _peer.Playback.QueuedSamples > 0;

    /// <summary>The user spoke over the voice: cut what is playing and forget what was waiting to be said.</summary>
    private void Interrupt(string reason, bool countAsBargeIn = true)
    {
        if (countAsBargeIn) Interlocked.Increment(ref _interrupts);
        SpeechItem? current;
        lock (_state)
        {
            Interlocked.Increment(ref _epoch);
            _fillers.Clear();
            current = _current;
            if (countAsBargeIn) CancelActiveDelegation();
            _peer.Playback.Clear();
        }
        _fillerAudioQueued = false;
        try { current?.Cts.Cancel(); } catch (ObjectDisposedException) { }
        Mark(reason);
    }

    // Called under _state so a cancellation cannot overtake creation of this delegation.
    private void CancelActiveDelegation()
    {
        if (_active is not { } delegation) return;
        _active = null;
        CancelQuietly(delegation.Cts);
        Emit("session.delegation.cancelled", delegationId: delegation.Id);
    }

    // ---- turns -> delegations ----

    private async Task TurnLoopAsync()
    {
        await foreach (var job in _turns.Reader.ReadAllAsync(_life.Token))
        {
            Interlocked.Increment(ref _turnBusy);
            try { await HandleTurnAsync(job).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _turnBusy); }
        }
    }

    private bool DelegationAllowed()
    {
        long now = _clock.ElapsedMilliseconds;
        while (_delegationTimes.Count > 0 && now - _delegationTimes.Peek() > 60_000) _delegationTimes.Dequeue();
        return _delegationTimes.Count < _settings.MaxDelegationsPerMinute;
    }

    private async Task HandleTurnAsync(TurnJob job)
    {
        if (!DelegationAllowed())
        {
            Interlocked.Increment(ref _rateLimited);
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastRateLimitedMs > 60_000)
            {
                _lastRateLimitedMs = now;
                EnqueueSpeech(ItemKind.Filler, Phrases.RateLimited, delta: false, precomputed: null);
            }
            return;
        }

        Mark("stt_start");
        var stt = await _speech.TranscribeAsync(job.Turn.Pcm, _life.Token).ConfigureAwait(false);
        Mark("stt_done");
        if (!stt.Ok) { await NoteFailureAsync("stt", stt.ErrorCode!).ConfigureAwait(false); return; }
        _sttFailStreak = 0;
        var (text, _) = GhostFilter.Filter(stt.Segments!);
        if (text.Length == 0) return;

        var delegation = new Delegation
        {
            Id = $"deleg_{Interlocked.Increment(ref _delegationSeq)}_{Guid.NewGuid():N}"[..24],
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
        };
        lock (_state)
        {
            Interrupt("new_delegation", countAsBargeIn: false);
            CancelActiveDelegation();
            _active = delegation;
            _delegationTimes.Enqueue(_clock.ElapsedMilliseconds);
            Interlocked.Exchange(ref _bargeInLatch, 0);
            // The coordinator needs the user's transcript before the delegation that carries it.
            Emit("session.input_transcript.delta", delta: text, startMs: job.StartMs, endMs: job.EndMs);
            Emit("session.delegation.created", delegationId: delegation.Id, offsetMs: job.EndMs);
        }
        Interlocked.Increment(ref _delegations);
        _trace?.Invoke(_id, "voice_end", job.LastVoicedAt);
        Mark("delegation_created");
        _ = Run("delegation-timers", () => WatchDelegationAsync(delegation));
    }

    /// <summary>The waiting phrase (audio only) after a delay without reply, then the failure phrase if Nova stays silent.</summary>
    private async Task WatchDelegationAsync(Delegation d)
    {
        try { await WatchCoreAsync(d).ConfigureAwait(false); }
        finally { d.Cts.Dispose(); } // the timers are the last user of the delegation's token
    }

    private async Task WatchCoreAsync(Delegation d)
    {
        try { await Task.Delay(_settings.WaitPhraseDelayMs, d.Cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (!d.Answered)
        {
            d.FillerSpoken = true;
            var precomputed = _waitAudio is { IsCompletedSuccessfully: true, Result: not null } && _settings.WaitPhrase == Phrases.Wait ? _waitAudio : null;
            EnqueueSpeech(ItemKind.Filler, _settings.WaitPhrase, delta: false, precomputed, d);
        }
        try { await Task.Delay(Math.Max(0, _settings.NovaTimeoutMs - _settings.WaitPhraseDelayMs), d.Cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (!d.Answered)
        {
            CancelFillers(d);
            EnqueueSpeech(ItemKind.Spoken, Phrases.NovaSilent, delta: true, precomputed: null, d);
        }
    }

    // ---- Nova's replies ----

    /// <summary>Called by the provider under the coordinator's gate: it records the update and returns at once.</summary>
    public bool OnDelegationUpdate(string delegationId, VoiceDelegationUpdate update)
    {
        if (IsClosing) return false;
        Emit("session.delegation.update.accepted", clientEventId: update.EventId);
        return _updates.Writer.TryWrite((delegationId, update));
    }

    public bool OnBackendUpdate(VoiceBackendUpdate update)
    {
        if (IsClosing) return false;
        Emit("session.delegation.update.accepted", clientEventId: update.EventId);
        // Said only when nobody is speaking or being listened to; a newer one replaces an older one (which stays unsaid).
        if (update.Mode == VoiceBackendUpdateModes.Speak) lock (_state) _pendingBackendSpeak = update.Content;
        return true;
    }

    private async Task UpdateLoopAsync()
    {
        await foreach (var (delegationId, update) in _updates.Reader.ReadAllAsync(_life.Token))
        {
            Mark("update_received");
            Delegation? d;
            lock (_state) d = _active;
            if (d is null || d.Id != delegationId) { Interlocked.Increment(ref _stale); continue; } // only the last delegation is read
            switch (update.Kind)
            {
                case "commentary":
                {
                    MarkAnswered(d);
                    var sentences = Oralizer.Oralize(update.Content);
                    if (sentences.Count > 0) EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, precomputed: null, d);
                    break;
                }
                case "failed":
                    MarkAnswered(d);
                    EnqueueSpeech(ItemKind.Spoken, Phrases.Failed, delta: true, precomputed: null, d);
                    break;
                case "thinking":
                    if (!d.Answered && !d.ThinkingSpoken && !d.FillerSpoken)
                    {
                        d.ThinkingSpoken = true;
                        EnqueueSpeech(ItemKind.Filler, Phrases.Thinking, delta: false, precomputed: null, d);
                    }
                    break;
            }
        }
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void MarkAnswered(Delegation d)
    {
        d.Answered = true;
        CancelQuietly(d.Cts);
        CancelFillers(d);
    }

    /// <summary>Any reply cancels the waiting phrase: queued, being synthesized or being played.</summary>
    private void CancelFillers(Delegation delegation)
    {
        lock (_state)
        {
            if (!ReferenceEquals(_active, delegation)) return;
            foreach (var item in _fillers) { try { item.Cts.Cancel(); } catch (ObjectDisposedException) { } }
            _fillers.Clear();
            var playingFiller = _current is { Kind: ItemKind.Filler } current ? current : null;
            if (playingFiller is not null || _fillerAudioQueued)
            {
                if (playingFiller is not null) CancelQuietly(playingFiller.Cts);
                _fillerAudioQueued = false;
                _peer.Playback.Clear();
            }
        }
    }

    private async Task BackendLoopAsync()
    {
        while (!_life.IsCancellationRequested)
        {
            await Task.Delay(100, _life.Token).ConfigureAwait(false);
            string? content = null;
            lock (_state)
            {
                if (_pendingBackendSpeak != null && !IsSpeaking() && !_detector.InSpeech && Volatile.Read(ref _turnBusy) == 0
                    && _rx.Reader.Count == 0)
                { content = _pendingBackendSpeak; _pendingBackendSpeak = null; }
            }
            if (content is null) continue;
            var sentences = Oralizer.Oralize(content);
            if (sentences.Count > 0) EnqueueSpeech(ItemKind.Spoken, sentences, delta: true, precomputed: null);
        }
    }

    // ---- speaking ----

    private void EnqueueSpeech(ItemKind kind, string text, bool delta, Task<short[]?>? precomputed,
        Delegation? delegation = null)
        => EnqueueSpeech(kind, Oralizer.Segment(text), delta, precomputed, delegation);

    private void EnqueueSpeech(ItemKind kind, IReadOnlyList<string> sentences, bool delta, Task<short[]?>? precomputed,
        Delegation? delegation = null)
    {
        lock (_state)
        {
            if (IsClosing || sentences.Count == 0 || (delegation is not null && !ReferenceEquals(_active, delegation))) return;
            var item = new SpeechItem
            {
                Kind = kind, Sentences = sentences, Delta = delta, Precomputed = precomputed,
                Epoch = _epoch, Cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token),
            };
            if (kind == ItemKind.Filler) _fillers.Add(item);
            Interlocked.Increment(ref _queuedItems);
            if (_speechQueue.Writer.TryWrite(item)) return;
            Interlocked.Decrement(ref _queuedItems);
            _fillers.Remove(item);
            item.Cts.Dispose();
        }
    }

    private async Task SpeechLoopAsync()
    {
        await foreach (var item in _speechQueue.Reader.ReadAllAsync(_life.Token))
        {
            Interlocked.Decrement(ref _queuedItems);
            lock (_state)
            {
                if (item.Cts.IsCancellationRequested || item.Epoch != _epoch) { item.Cts.Dispose(); continue; }
                Interlocked.Exchange(ref _bargeInLatch, 0);
                Interlocked.Increment(ref _busy);
                _current = item;
            }
            try { await PlayAsync(item).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (TtsFailure failure) { await NoteFailureAsync("tts", failure.Code).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _log($"[voice-pipeline] {_id}: speaking failed ({ex.GetType().Name})");
                await NoteFailureAsync("tts", ex is NotSupportedException ? "tts_bad_audio" : "tts_failed").ConfigureAwait(false);
            }
            finally
            {
                // Drop what a cut item left in the buffer while the voice still counts as speaking, then release the item.
                if (item.Cts.IsCancellationRequested) _peer.Playback.Clear();
                lock (_state) { if (ReferenceEquals(_current, item)) _current = null; }
                Interlocked.Decrement(ref _busy);
                item.Cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Says the sentences of one item. The audio of each arrives as the backend produces it and goes to the playback
    /// buffer at once; the next sentence is requested as soon as the previous one has arrived, so it is ready while the
    /// previous one plays. A sentence is reported as said only when its audio was played.
    /// </summary>
    private async Task PlayAsync(SpeechItem item)
    {
        var ct = item.Cts.Token;
        var sentences = item.Sentences;
        var current = StartSentence(sentences[0], item.Precomputed, ct);
        for (int i = 0; i < sentences.Count; i++)
        {
            bool any = false;
            try
            {
                await foreach (var chunk in current.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!any && i == 0) Mark("first_tts_audio");
                    any = true;
                    lock (_state)
                    {
                        if (item.Epoch != _epoch) return;
                        _peer.Playback.Enqueue(chunk);
                    }
                }
            }
            catch (ChannelClosedException closed) when (closed.InnerException is { } cause)
            {
                // The producer failed: a channel completed with an error reports it wrapped.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
            }
            ct.ThrowIfCancellationRequested();
            if (!any) throw new TtsFailure("tts_no_audio");
            _ttsFailStreak = 0;
            if (i + 1 < sentences.Count) current = StartSentence(sentences[i + 1], null, ct);
            Interlocked.Increment(ref _sentences);
            if (item.Kind == ItemKind.Filler && i == sentences.Count - 1)
            {
                _fillerAudioQueued = true;
                _peer.Playback.NotifyWhenPlayed(() => _fillerAudioQueued = false);
            }
            if (item.Delta)
            {
                var spoken = sentences[i] + " ";
                _peer.Playback.NotifyWhenPlayed(() =>
                {
                    lock (_state)
                    {
                        if (item.Epoch != _epoch) return;
                        long now = _clock.ElapsedMilliseconds;
                        Emit("session.output_transcript.delta", delta: spoken, startMs: now, endMs: now);
                    }
                });
            }
        }
    }

    private ChannelReader<short[]> StartSentence(string text, Task<short[]?>? precomputed, CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<short[]>(new() { SingleWriter = true });
        _ = Task.Run(async () =>
        {
            try
            {
                if (precomputed != null && await precomputed.ConfigureAwait(false) is { } ready)
                    channel.Writer.TryWrite(ready);
                else
                {
                    await using var stream = await _speech.OpenSpeechAsync(text, ct).ConfigureAwait(false);
                    if (!stream.Success) throw new TtsFailure(stream.ErrorCode!);
                    await foreach (var chunk in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, ct).ConfigureAwait(false))
                        channel.Writer.TryWrite(chunk);
                }
                channel.Writer.TryComplete();
            }
            catch (Exception ex) { channel.Writer.TryComplete(ex); }
        }, CancellationToken.None);
        return channel.Reader;
    }

    private async Task<short[]?> SynthesizeAsync(string text, CancellationToken ct)
    {
        await using var stream = await _speech.OpenSpeechAsync(text, ct).ConfigureAwait(false);
        if (!stream.Success) return null;
        var all = new List<short>();
        await foreach (var chunk in TtsAudioReader.ReadAsync(stream.Body, stream.ContentType, ct).ConfigureAwait(false))
            all.AddRange(chunk);
        return all.Count == 0 ? null : all.ToArray();
    }

    // ---- failures of the speech capabilities ----

    private Task NoteFailureAsync(string capability, string code)
    {
        if (IsClosing || _life.IsCancellationRequested) return Task.CompletedTask;
        bool isStt = capability == "stt";
        if (isStt) { Interlocked.Increment(ref _sttFailures); _sttFailStreak++; }
        else { Interlocked.Increment(ref _speechFailures); _ttsFailStreak++; }
        int streak = isStt ? _sttFailStreak : _ttsFailStreak;
        _log($"[voice-pipeline] {_id}: {capability} failed ({code}), {streak} in a row");
        if (FatalCodes.Contains(code) || streak >= _settings.FatalFailureStreak)
        {
            _ = Safe.RunAsync(() => FailAsync($"{capability}_unavailable", $"The {(isStt ? "speech-to-text" : "text-to-speech")} capability is unavailable ({code})"), _log);
            return Task.CompletedTask;
        }
        // A transient failure: say it when the voice can still speak, so the user does not wait in silence.
        if (isStt) EnqueueSpeech(ItemKind.Filler, Phrases.NotHeard, delta: false, precomputed: null);
        return Task.CompletedTask;
    }
}
