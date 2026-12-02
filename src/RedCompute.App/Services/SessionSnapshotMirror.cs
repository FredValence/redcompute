using System.Collections.Concurrent;
using RedCompute.App.Services.SessionBindings;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

/// <summary>
/// The latest saved snapshot of each session and the queue of upserts that mirror it to RedLeaf.
///
/// Two things must never disagree: the latest snapshot recorded for a session and the upsert queued
/// for it (the stream client's pending dictionary is latest-wins, an overwrite, not a TryAdd). So
/// "record the latest and queue it" (<see cref="Publish"/>) and "read the latest and queue it again"
/// (<see cref="Requeue"/>) take the same per-session lock: a save can never slip between the read and
/// the queueing and then be overwritten by the older snapshot that was read. The lock covers a
/// dictionary write, the entity build (a title lookup and, for a session with a job, one job read) and
/// a serialize into the pending dictionary. It is per session, so a turn's saves for one session are
/// the only ones that ever wait on each other, and those already run one after the other.
/// </summary>
internal sealed class SessionSnapshotMirror(
    Func<AiSessionSnapshot, (string Slug, string Name, object Data)?> prepare,
    Action<string, string, object> enqueue)
{
    private readonly ConcurrentDictionary<string, AiSessionSnapshot> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test seam: runs under the session's lock, right after the re-queue read the latest snapshot.</summary>
    internal Action? AfterReadForTest { get; set; }

    public static string Key(string provider, string sessionId) => $"{provider}:{sessionId}";

    /// <summary>
    /// The key a provider's own save is recorded under (<see cref="Publish"/> uses the snapshot's native
    /// provider and runtime id) for the session an endpoint answers about. A session with a binding is
    /// answered under its logical id, so its native thread is the binding's active one; without a
    /// binding the session's own provider and id are the native ones.
    /// </summary>
    public static string KeyFor(string provider, string sessionId, SessionBindingSnapshot? binding)
        => binding?.Active.Native is { } native
            ? Key(native.Target.ProviderId, native.RuntimeSessionId)
            : Key(provider, sessionId);

    public AiSessionSnapshot? Latest(string key) => _latest.GetValueOrDefault(key);

    private object Gate(string key) => _gates.GetOrAdd(key, _ => new object());

    /// <summary>A provider's save: record it as the latest and queue its upsert, as one step.</summary>
    public void Publish(AiSessionSnapshot snap)
    {
        var key = Key(snap.Provider, snap.Id);
        lock (Gate(key))
        {
            _latest[key] = snap;
            if (prepare(snap) is { } upsert) enqueue(upsert.Slug, upsert.Name, upsert.Data);
        }
    }

    /// <summary>Queue the session's latest snapshot again (a changed title or binding). Never records anything.</summary>
    public void Requeue(string key) => Requeue(key, null);

    private void Requeue(string key, AiSessionSnapshot? unlessStill)
    {
        lock (Gate(key))
        {
            if (!_latest.TryGetValue(key, out var latest)) return;
            AfterReadForTest?.Invoke();
            if (ReferenceEquals(latest, unlessStill)) return;
            if (prepare(latest) is { } upsert) enqueue(upsert.Slug, upsert.Name, upsert.Data);
        }
    }

    /// <summary>
    /// Writes the session's latest snapshot with <paramref name="write"/> and waits for it, bounded.
    /// Afterwards the latest snapshot is queued again whenever the write did not end cleanly (a
    /// cancelled PUT may still be applied by RedLeaf later, after a newer flush) or a newer snapshot
    /// exists. Never throws.
    ///
    /// What this cannot close: a write of ours that RedLeaf applies after the re-queued upsert has
    /// flushed. That needs RedLeaf to be more than one flush tick (500 ms) late on a single PUT, and
    /// only a versioned or conditional write in RedLeaf (reject an older snapshot) would exclude it.
    /// A flush already in flight when the resume answers can likewise still land after our write for
    /// up to one tick; it carries the state before the resume. Neither is closable from here.
    /// </summary>
    public async Task<bool> SettleAsync(string key,
        Func<(string Slug, string Name, object Data), CancellationToken, Task> write,
        TimeSpan bound, Action<string> log, CancellationToken ct)
    {
        if (!_latest.TryGetValue(key, out var sent)) return true;
        var clean = await SessionMirrorSettle.BoundedAsync(async token =>
        {
            if (prepare(sent) is { } upsert) await write(upsert, token);
        }, bound, log, ct);
        try { Requeue(key, clean ? sent : null); }
        catch (Exception ex) { log($"[Mirror] Could not queue the latest session snapshot again ({ex.Message})"); }
        return clean;
    }
}
