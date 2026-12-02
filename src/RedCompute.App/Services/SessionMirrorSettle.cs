namespace RedCompute.App.Services;

/// <summary>
/// Waits, for a bounded time, for one session's mirror write to reach RedLeaf.
/// Session reads are served from RedLeaf's `ai-session` entity, and the mirror's usual path is the
/// stream client's debounced upsert queue (flushed every 500 ms), so a read that starts right after
/// a transition's answer can still see the state before it. An endpoint whose caller acts on its own
/// answer (resume) awaits this write first.
///
/// Never throws and never outlives the bound: when RedLeaf is slow, down or rejects the write, the
/// transition's answer is still sent, the queued upsert (which the caller leaves in place) lands on
/// its own, and reads show the previous state until it does, as they did before this wait existed.
/// </summary>
internal static class SessionMirrorSettle
{
    /// <summary>Long enough for a local RedLeaf round trip under load, short enough that a resume never hangs on it.</summary>
    public static readonly TimeSpan DefaultBound = TimeSpan.FromSeconds(2);

    /// <returns>true when the write completed within the bound; false when it timed out, failed or the caller left.</returns>
    public static async Task<bool> BoundedAsync(Func<CancellationToken, Task> write, TimeSpan bound,
        Action<string> log, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(bound);
        try
        {
            await write(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            log(ct.IsCancellationRequested
                ? "[Mirror] Caller left before the session write settled; the queued upsert will land"
                : $"[Mirror] Session write did not settle within {bound.TotalMilliseconds:0} ms; the queued upsert will land");
            return false;
        }
        catch (Exception ex)
        {
            log($"[Mirror] Session write failed ({ex.Message}); the queued upsert will land");
            return false;
        }
    }
}
