using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>
/// Gives a Windows session its own Git Bash mount table. MSYS keeps fstab in a user-shared
/// mapping keyed by the runtime installation. A private copy of usr/bin gives Bash and its
/// child tools a new installation key. Keep the rest of Git's userland available as mounts.
/// </summary>
public static class WindowsSessionGitBash
{
    public const string ClaudeBashPathVariable = "CLAUDE_CODE_GIT_BASH_PATH";

    private static readonly string[] NativeRuntimes = ["mingw32", "mingw64", "mingwarm64", "clangarm64", "ucrt64"];

    private const long RuntimeLimit = 256L * 1024 * 1024;
    internal const long FreeSpaceFloor = 4L * 1024 * 1024 * 1024;
    private static readonly object BudgetGate = new();
    private static readonly Dictionary<string, long> StagedBytes = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string>? WithIsolation(
        IExecutionHost host, IReadOnlyDictionary<string, string>? environment, bool claude, bool confidential, Action<string, Guid?> log)
        => host.Platform.IsWindows
            ? new Request(environment ?? new Dictionary<string, string>(), claude, confidential, log) : environment;

    internal sealed class Request(
        IReadOnlyDictionary<string, string> environment, bool claude, bool confidential, Action<string, Guid?> log)
        : Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase)
    {
        public bool Claude { get; } = claude;
        public bool Confidential { get; } = confidential;
        public Action<string, Guid?> Log { get; } = log;
    }

    internal static Runtime? Prepare(LocalExecutionHost host, Request request)
    {
        var environment = request;
        var claude = request.Claude;
        if (!host.Platform.IsWindows)
            return null;

        var hasScratch = environment.TryGetValue("TMPDIR", out var scratch) && Directory.Exists(scratch);
        if (request.Confidential && !hasScratch)
            throw new WindowsGitBashIsolationException("Confidential Windows sessions require an isolated Git Bash scratch directory. Restore scratch storage and retry.");

        var path = environment.TryGetValue("PATH", out var pathOverride)
            ? pathOverride
            : host.Platform.GetEnvironmentVariable("PATH") ?? "";
        string? configured = null;
        if (claude && !environment.TryGetValue(ClaudeBashPathVariable, out configured))
            configured = host.Platform.GetEnvironmentVariable(ClaudeBashPathVariable);

        var programFiles = host.Platform.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localPrograms = Path.Combine(host.Platform.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        var git = FindGitRoot(path, configured, programFiles, localPrograms);
        if (git is null)
        {
            if (request.Confidential)
                throw new WindowsGitBashIsolationException("Confidential Windows sessions require an isolated Git Bash runtime. Install Git for Windows or correct the configured Git Bash path, then retry.");
            return null;
        }
        if (!hasScratch)
            throw new WindowsGitBashIsolationException("Isolated Git Bash requires a scratch directory. Restore scratch storage and retry.");

        Runtime runtime;
        try { runtime = PrepareInstallation(host, git, scratch!, request.Log); }
        catch (Exception ex) when (ex is not WindowsGitBashIsolationException && (ex is IOException or UnauthorizedAccessException))
        {
            throw new WindowsGitBashIsolationException("Could not create the isolated Git Bash runtime. Check the session scratch storage and retry.", ex);
        }
        var installation = runtime.Root;
        var wrapperBin = Path.Combine(installation, "bin");
        var usrBin = Path.Combine(git, "usr", "bin");
        var pathEntries = path.Split(';').Select(entry =>
            DirectoryEquals(entry.Trim().Trim('"'), usrBin) ? Path.Combine(installation, "usr", "bin") : entry);
        var updated = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = wrapperBin + ";" + string.Join(';', pathEntries),
        };
        if (claude)
            updated[ClaudeBashPathVariable] = Path.Combine(wrapperBin, "bash.exe");
        runtime.Environment = updated;
        return runtime;
    }

    private static string? FindGitRoot(string path, string? configured, string programFiles, string localPrograms)
    {
        // Claude can select a particular distribution. Preserve an explicit non-Git Bash shell.
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var dir = Path.IsPathFullyQualified(configured) ? Path.GetDirectoryName(configured) : null;
            return dir is null ? null : FindRootForBin(dir);
        }

        foreach (var entry in path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim('"');
            if (Path.IsPathFullyQualified(dir) && FindRootForBin(dir) is { } root)
                return root;
        }
        return new[] { Path.Combine(programFiles, "Git"), Path.Combine(localPrograms, "Git") }
            .FirstOrDefault(IsGitRoot);
    }

    private static string? FindRootForBin(string directory)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));
        if (parent is null)
            return null;
        var root = Path.GetFileName(parent).Equals("usr", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(parent)
            : parent;
        return root is not null && !Path.GetFileName(root).StartsWith(".redcompute-git-bash-", StringComparison.OrdinalIgnoreCase)
            && IsGitRoot(root) ? root : null;
    }

    private static bool IsGitRoot(string root) =>
        File.Exists(Path.Combine(root, "bin", "bash.exe"))
        && File.Exists(Path.Combine(root, "bin", "sh.exe"))
        && File.Exists(Path.Combine(root, "usr", "bin", "bash.exe"))
        && File.Exists(Path.Combine(root, "usr", "bin", "msys-2.0.dll"))
        && File.Exists(Path.Combine(root, "etc", "fstab"));

    private static Runtime PrepareInstallation(LocalExecutionHost host, string git, string scratch, Action<string, Guid?> log)
    {
        var mounts = BuildFstab(git, scratch);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true };
        var files = Directory.EnumerateFiles(Path.Combine(git, "usr", "bin"), "*", options)
            .Concat(Directory.EnumerateFiles(Path.Combine(git, "etc"), "*", options))
            .Select(path => Path.GetRelativePath(git, path))
            .Where(path => !path.Equals(@"etc\fstab", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(@"etc\fstab.d\", StringComparison.OrdinalIgnoreCase))
            .Concat([@"bin\bash.exe", @"bin\sh.exe"])
            .Select(name => (Name: name, Source: new FileInfo(Path.Combine(git, name))))
            .ToArray();
        var bytes = checked(files.Sum(file => file.Source.Length) + Encoding.UTF8.GetByteCount(mounts));
        if (bytes > RuntimeLimit)
            throw new WindowsGitBashIsolationException("The installed Git Bash runtime exceeds the 256 MiB private copy limit. Select a standard Git for Windows installation and retry.");

        // Resolve mapped scratch paths before accounting for concurrent copies on the same volume.
        var physicalScratch = host.Files.GetFinalDirectoryPath(host.Path(scratch)) ?? scratch;
        var volume = Path.GetPathRoot(physicalScratch)
            ?? throw new WindowsGitBashIsolationException("Could not identify the Git Bash scratch volume. Restore scratch storage and retry.");
        var readFreeBytes = host.ReadGitBashFreeBytes ?? DiskFreeBytes;
        // Allow for filesystem allocation overhead as well as file contents and fstab.
        var estimate = checked(bytes + 64L * 1024 * (files.Length + 1));
        Reserve(volume, estimate, _ => readFreeBytes(physicalScratch));

        var root = Path.Combine(scratch, ".redcompute-git-bash-" + Guid.NewGuid().ToString("N"));
        var runtime = new Runtime(root, log);
        try
        {
            long copied = Encoding.UTF8.GetByteCount(mounts);
            foreach (var file in files)
            {
                var destination = Path.Combine(root, file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                file.Source.CopyTo(destination);
                copied = checked(copied + new FileInfo(destination).Length);
                if (copied > bytes)
                    throw new WindowsGitBashIsolationException("Git for Windows changed while the session runtime was being prepared.");
            }
            // The native wrapper finds its installation from the MinGW bin directory.
            // MSYS resolves the actual native tools through fstab.
            foreach (var directory in NativeRuntimes)
                if (Directory.Exists(Path.Combine(git, directory, "bin")))
                    Directory.CreateDirectory(Path.Combine(root, directory, "bin"));
            File.WriteAllText(Path.Combine(root, "etc", "fstab"), mounts);
            EnsureAvailable(ReadFreeBytes(physicalScratch, readFreeBytes), 0);
            return runtime;
        }
        catch
        {
            runtime.Retire();
            throw;
        }
        finally
        {
            Release(volume, estimate);
        }
    }

    internal static void Reserve(string volume, long bytes, Func<string, long> readFreeBytes)
    {
        lock (BudgetGate)
        {
            var staged = StagedBytes.GetValueOrDefault(volume);
            EnsureAvailable(ReadFreeBytes(volume, readFreeBytes), checked(staged + bytes));
            StagedBytes[volume] = staged + bytes;
        }
    }

    internal static void Release(string volume, long bytes)
    {
        lock (BudgetGate)
        {
            var remaining = StagedBytes[volume] - bytes;
            if (remaining == 0)
                StagedBytes.Remove(volume);
            else
                StagedBytes[volume] = remaining;
        }
    }

    private static long ReadFreeBytes(string volume, Func<string, long> readFreeBytes)
    {
        try { return readFreeBytes(volume); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            throw new WindowsGitBashIsolationException("Could not check free space on the Git Bash scratch volume. Restore scratch storage and retry.", ex);
        }
    }

    private static long DiskFreeBytes(string directory)
    {
        if (!Path.EndsInDirectorySeparator(directory))
            directory += Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceExW(directory, out var free, IntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (long)Math.Min(free, long.MaxValue);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string directory, out ulong available, IntPtr totalBytes, IntPtr totalFreeBytes);

    private static void EnsureAvailable(long free, long staged)
    {
        if (free - staged < FreeSpaceFloor)
            throw new WindowsGitBashIsolationException("Too little free space for an isolated Git Bash runtime. Free space on the session scratch volume so at least 4 GiB will remain after the copy, then retry.");
    }

    internal sealed class Runtime(string root, Action<string, Guid?> log)
    {
        private int _retired;
        public string Root { get; } = root;
        public IReadOnlyDictionary<string, string> Environment { get; set; } = null!;

        public void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) == 0)
                _ = Task.Run(DeleteAsync);
        }

        private async Task DeleteAsync()
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root))
                    {
                        // This name was generated for this launch. Never traverse a replacement junction.
                        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
                            break;
                        Directory.Delete(Root, recursive: true);
                    }

                    return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                // A just-reaped Windows descendant can still be unmapping its DLLs.
                await Task.Delay(100).ConfigureAwait(false);
            }
            log("[Git Bash] Could not retire a private runtime directory. Scratch retention will retry.", null);
        }
    }

    private static string BuildFstab(string git, string scratch)
    {
        var mounts = new StringBuilder();
        foreach (var line in File.ReadLines(Path.Combine(git, "etc", "fstab")))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && (fields[1] == "/tmp" || fields[1].StartsWith("/tmp/", StringComparison.Ordinal)))
                continue;
            mounts.AppendLine(line);
        }

        AddMount(mounts, scratch, "/tmp");
        foreach (var name in NativeRuntimes)
        {
            var directory = Path.Combine(git, name);
            if (Directory.Exists(directory))
                AddMount(mounts, directory, "/" + name);
        }
        AddSharedDirectories(mounts, Path.Combine(git, "usr"), "/usr", "bin");
        return mounts.ToString();
    }

    private static void AddSharedDirectories(
        StringBuilder mounts, string source, string posixParent, params string[] excluded)
    {
        foreach (var directory in Directory.EnumerateDirectories(source).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(directory);
            if (!excluded.Contains(name, StringComparer.OrdinalIgnoreCase))
                AddMount(mounts, directory, posixParent + "/" + name);
        }
    }

    private static void AddMount(StringBuilder mounts, string source, string destination) =>
        mounts.Append(EscapeFstabPath(source.Replace('\\', '/'))).Append(' ')
            .Append(EscapeFstabPath(destination)).AppendLine(" ntfs binary,posix=0,noacl 0 0");

    private static string EscapeFstabPath(string path) => path.Replace(" ", @"\040");

    private static bool DirectoryEquals(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left).Replace('/', '\\'),
            Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A Windows session could not prepare its own Git Bash runtime.</summary>
public sealed class WindowsGitBashIsolationException(string message, Exception? inner = null) : IOException(message, inner);
