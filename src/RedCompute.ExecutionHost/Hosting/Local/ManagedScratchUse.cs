using System.Security.Cryptography;
using System.Text;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>Read side of RedLeaf's scratch lease. The contained provider tree owns it until reaped.</summary>
internal sealed class ManagedScratchUse(string path, FileStream lease) : IDisposable
{
    private const string LeaseDirectory = ".redleaf-scratch-leases";
    private const string ExecutionMarker = ".redleaf-scratch-execution";
    private int _disposed;

    internal static ManagedScratchUse? Acquire(string? scratch, bool create = true)
    {
        if (string.IsNullOrWhiteSpace(scratch) || !Path.IsPathFullyQualified(scratch)) return null;

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scratch));
        for (var root = Path.GetDirectoryName(path); root is not null; root = Path.GetDirectoryName(root))
        {
            var directory = Path.Combine(root, LeaseDirectory);
            if (!Directory.Exists(directory)) continue;
            var segments = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
            if (segments.Length < 2) return null;
            var owner = Path.Combine(root, segments[0]);
            var unit = Path.Combine(owner, segments[1]);
            return Acquire(path, unit, directory, segments[0] + "/" + segments[1], create);
        }
        return null;
    }

    private static ManagedScratchUse? Acquire(string path, string unit, string directory, string relative, bool create)
    {
        if (OperatingSystem.IsWindows()) relative = relative.ToUpperInvariant();
        var bucket = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative)))[..3];
        var lease = OpenShared(Path.Combine(directory, bucket));
        try
        {
            if (create) Directory.CreateDirectory(path);
            else if (!Directory.Exists(path))
            {
                lease.Dispose();
                return null;
            }
            Touch(unit);
            return new ManagedScratchUse(unit, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static FileStream OpenShared(string path)
    {
        // Retirement holds the exclusive handle only through its final check and rename.
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(20); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Touch(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { lease.Dispose(); }
    }

    private static void Touch(string path)
    {
        var marker = Path.Combine(path, ExecutionMarker);
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
    }
}
