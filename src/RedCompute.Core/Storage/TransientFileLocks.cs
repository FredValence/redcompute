// Compiled into RedCompute.Core (public) and, as a linked source, into RedCompute.NodeLink (internal: NodeLink references
// nothing, and Leaf Node, which references both, must see one type).
namespace RedCompute.Core.Storage;

/// <summary>
/// Windows refuses to open a file without sharing, rename it, replace it or delete it while another process has it open
/// without the matching sharing. Antivirus and the indexer open a file just written for a moment to read it, and so does a
/// reader of a state file (<c>File.ReadAllBytes</c> shares reads only). Those holds last milliseconds to a second or two,
/// so an operation that fails with a sharing violation, a lock violation or access denied is tried again with a short
/// backoff for a bounded time before the error stands. Elsewhere an open file never blocks these, so the first error
/// stands at once. Any other error stands at once everywhere.
/// </summary>
#if REDCOMPUTE_NODELINK
internal
#else
public
#endif
static class TransientFileLocks
{
    /// <summary>For a small state, marker or segment file.</summary>
    public static readonly TimeSpan SmallFile = TimeSpan.FromSeconds(2);

    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>Runs <paramref name="operation"/>, again after a short wait while it fails as a held file does, for up to <paramref name="budget"/>.</summary>
    public static void Retry(Action operation, TimeSpan budget)
        => Retry<object?>(() =>
        {
            operation();
            return null;
        }, budget);

    /// <summary>Runs <paramref name="operation"/> (an open, say), again after a short wait while it fails as a held file does, for up to <paramref name="budget"/>.</summary>
    public static T Retry<T>(Func<T> operation, TimeSpan budget)
    {
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        for (var delay = 10; ; delay = Math.Min(delay * 2, 250))
        {
            try
            {
                return operation();
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && IsHeld(error) && Environment.TickCount64 + delay < deadline)
            {
                Thread.Sleep(delay);
            }
        }
    }

    /// <summary>Whether <paramref name="error"/> is what Windows says while another process holds the file.</summary>
    public static bool IsHeld(Exception error)
        => error is UnauthorizedAccessException
           || error is IOException { HResult: AccessDenied or SharingViolation or LockViolation };
}
