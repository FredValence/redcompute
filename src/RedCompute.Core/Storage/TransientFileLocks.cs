// Compiled into RedCompute.Core (public) and, as a linked source, into RedCompute.NodeLink (internal: NodeLink references
// nothing, and Leaf Node, which references both, must see one type).
namespace RedCompute.Core.Storage;

/// <summary>
/// Windows refuses to open a file without sharing, rename it, replace it or delete it while another process has it open
/// without the matching sharing. Antivirus and the indexer open a file just written for a moment to read it, and so does a
/// reader of a state file (<c>File.ReadAllBytes</c> shares reads only). Those holds last milliseconds to a second or two,
/// so an operation that fails as a held file does is tried again with a short backoff for a bounded time before the error
/// stands. Elsewhere an open file never blocks these (and concurrent renames over one name all succeed: 3200 of 3200 on
/// ext4), so the first error stands at once. Any other error stands at once everywhere.
/// <para>
/// What a held file makes Windows say, measured on NTFS (Windows 11 26200, .NET 9) with the holder on another thread:
/// <c>File.Move(overwrite)</c> over a held destination is access denied whatever the holder shares (an attribute-only
/// handle included), and so is a rename colliding with another writer's; a held source is a sharing violation unless the
/// holder shares delete. <c>File.Replace</c> is a sharing violation for a held source, or a held destination that does
/// not share delete; a held backup (any handle) is <c>ERROR_UNABLE_TO_REMOVE_REPLACED</c>, and that failure leaves all
/// three files as they were, so it is retried too. <c>ERROR_UNABLE_TO_MOVE_REPLACEMENT</c> (0x498, 0x4AB), which can
/// leave the files moved, never occurred, read handles, delete access and memory mappings alike, and stands at once.
/// </para>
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
    private const int UnableToRemoveReplaced = unchecked((int)0x80070497);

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
           || error is IOException { HResult: AccessDenied or SharingViolation or LockViolation or UnableToRemoveReplaced };
}
