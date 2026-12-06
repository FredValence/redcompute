using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RedCompute.Core.Storage;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>A confined open refused or failed: an <see cref="AssetErrors"/> code and a sentence for the local log.</summary>
public sealed class AssetRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// One file opened inside an asset root by handle (S8 R1; Storage Audit 3 finding 1: check the opened file, not only a
/// path before the open). The root is a fixed relative path below a trusted base, and no link is followed anywhere
/// between the base and the file (S8 R6 F3: before, only the root's last component was checked, so a link at
/// <c>assets/&lt;node id&gt;</c> or <c>assets</c> redirected the read to a copy elsewhere).
/// <para>
/// The trusted base is the node's data folder as configured (<see cref="NodePaths.Data"/>: <c>%LOCALAPPDATA%\LeafNode</c>,
/// <c>$XDG_DATA_HOME/leaf-node/data</c>, or <c>LEAF_NODE_HOME</c>). It is opened following links, so a link at or above
/// it is accepted: its place is the owner's or the OS's configuration (a profile or home redirected to another disk is
/// such a link), and whoever can replace it can already replace <c>node.json</c> and everything else the agent keeps
/// there. Below it the agent itself creates every folder and never a link, so a link there is refused, whoever made it.
/// </para>
/// <list type="bullet">
/// <item>Windows: the base is opened and its final path B read. The root is opened at B plus the components without
/// following a reparse point at the last one (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>) and must be a plain directory whose
/// final path is exactly B plus the components: a junction, symbolic link or other name-surrogate reparse point at any
/// component below B would make it another path. The root is held without <c>FILE_SHARE_DELETE</c>, so it cannot be
/// renamed or replaced meanwhile. The file is opened the same way, by the root's final path, sharing only reads (no
/// writer, rename or delete while it is held); the opened handle must be a plain file, not a reparse point, with one
/// link, and its final path must be exactly the root's final path plus the name.</item>
/// <item>Linux: the base is opened and its <c>/proc/self/fd</c> path B read. The root is opened from the base's
/// descriptor with <c>openat2(O_DIRECTORY|O_NOFOLLOW, RESOLVE_NO_SYMLINKS|RESOLVE_NO_MAGICLINKS|RESOLVE_BENEATH)</c>
/// (Linux 5.6+) or, where that call is missing or filtered (<c>ENOSYS</c>, <c>EPERM</c>, <c>EINVAL</c>, <c>E2BIG</c>,
/// <c>EAGAIN</c>), one component at a time with <c>openat(dir, component, O_DIRECTORY|O_NOFOLLOW)</c>; either way a
/// symbolic link at any component fails the open. The root's <c>/proc/self/fd</c> path must then be exactly B plus the
/// components. The file is opened with <c>openat(root, name, O_NOFOLLOW)</c>; <c>statx</c> of the opened descriptor must
/// say a regular file with one link, and its <c>/proc/self/fd</c> path must be exactly the root's plus the name.</item>
/// </list>
/// Every check is on an opened handle, the file is opened under the held root and its own path is checked last, so a
/// swap after a check cannot redirect what is read. A refusal is <see cref="AssetErrors.UnsafePath"/> (a missing
/// component <see cref="AssetErrors.Missing"/>) before any byte is read. Not covered: a mount (a Linux bind mount
/// needs <c>CAP_SYS_ADMIN</c>), which is no link. The name and the components are plain names (no separator,
/// <c>.</c>, <c>..</c> or stream); the name is the kernel's asset-id grammar.
/// </summary>
public sealed class ConfinedFile : IDisposable
{
    private readonly SafeFileHandle _root;

    private ConfinedFile(SafeFileHandle root, SafeFileHandle file, long length, string rootResolution)
    {
        _root = root;
        Handle = file;
        Length = length;
        RootResolution = rootResolution;
    }

    public SafeFileHandle Handle { get; }

    /// <summary>The size the opened handle reports.</summary>
    public long Length { get; }

    public bool IsDisposed => Handle.IsClosed;

    /// <summary>How the root was reached: <c>final-path</c> (Windows), <c>openat2</c> or <c>walk</c> (Linux).</summary>
    internal string RootResolution { get; }

    /// <summary>
    /// Opens <paramref name="name"/> in the folder <paramref name="below"/> names under <paramref name="trustedBase"/>,
    /// following no link below the base (see the class).
    /// </summary>
    public static ConfinedFile Open(string trustedBase, IReadOnlyList<string> below, string name) =>
        Open(trustedBase, below, name, LinuxRootWalk.Auto);

    /// <summary>Linux: <see cref="LinuxRootWalk.ComponentWalk"/> skips <c>openat2</c> (tests reach the fallback with it).</summary>
    internal enum LinuxRootWalk { Auto, ComponentWalk }

    internal static ConfinedFile Open(string trustedBase, IReadOnlyList<string> below, string name, LinuxRootWalk walk)
    {
        if (!AssetIds.IsAssetId(name)) throw new AssetRefusedException(AssetErrors.IdInvalid, "The name is not an asset id.");
        if (string.IsNullOrEmpty(trustedBase) || below.Count == 0 || !below.All(IsPlainName))
            throw new ArgumentException("The root is plain folder names below a base.", nameof(below));
        if (OperatingSystem.IsWindows()) return OpenWindows(trustedBase, below, name);
        if (OperatingSystem.IsLinux()) return OpenLinux(trustedBase, below, name, walk);
        throw new AssetRefusedException(AssetErrors.UnsafePath, "Confined asset reads exist on Windows and Linux only.");
    }

    internal static bool IsPlainName(string component) =>
        component is { Length: > 0 and <= 255 } and not ("." or "..")
        && component.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>
    /// Reads the whole file into memory, at most <paramref name="maxBytes"/>: a file that holds more fails, so what the
    /// caller hashes is all the file had.
    /// </summary>
    public byte[] ReadAll(long maxBytes)
    {
        if (Length > maxBytes) throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file has {Length} bytes, not {maxBytes}.");
        var buffer = new byte[checked((int)maxBytes + 1)];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(Handle, buffer.AsSpan(total), total);
            if (read == 0) break;
            total += read;
        }
        if (total > maxBytes) throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file holds more than {maxBytes} bytes.");
        return buffer.AsSpan(0, total).ToArray();
    }

    /// <summary>
    /// The SHA-256 of the whole file, read from the handle in 1 MiB blocks: a file that holds more or fewer bytes than
    /// <see cref="Length"/> fails, so what is hashed is exactly what the handle reported.
    /// </summary>
    public string ComputeSha256(CancellationToken ct = default)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(Handle, buffer, offset);
            if (read == 0) break;
            offset += read;
            if (offset > Length) throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file holds more than its {Length} bytes.");
            sha.AppendData(buffer, 0, read);
        }
        if (offset != Length) throw new AssetRefusedException(AssetErrors.IntegrityMismatch, $"The file holds {offset} bytes, not {Length}.");
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>Reads at <paramref name="offset"/> from the held handle; 0 at the end.</summary>
    public int ReadAt(Span<byte> buffer, long offset) => RandomAccess.Read(Handle, buffer, offset);

    public void Dispose()
    {
        Handle.Dispose();
        _root.Dispose();
    }

    // ================================================================= Windows

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x80;
    private const uint FileListDirectory = 0x1;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const uint FlagSequentialScan = 0x08000000;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeReparsePoint = 0x400;
    private const uint FileTypeDisk = 1;

    /// <summary>
    /// The root, opened without following a reparse point and held without <c>FILE_SHARE_DELETE</c> (it cannot be renamed
    /// or replaced while held): a plain directory whose final path is exactly the base's final path plus the components.
    /// </summary>
    internal static (SafeFileHandle Root, string FinalPath) OpenRootWindows(string trustedBase, IReadOnlyList<string> below)
    {
        var expectedRoot = BaseFinalPath(trustedBase).TrimEnd('\\') + "\\" + string.Join('\\', below);
        // FILE_LIST_DIRECTORY, not only FILE_READ_ATTRIBUTES: a handle with attribute access alone takes no part in
        // sharing checks, so the missing FILE_SHARE_DELETE would not stop a rename (S8 product surface finding).
        var rootHandle = CreateFileW(expectedRoot, FileListDirectory | FileReadAttributes, FileShare.Read | FileShare.Write, IntPtr.Zero, OpenExisting,
            FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (rootHandle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            rootHandle.Dispose();
            throw new AssetRefusedException(error is 2 or 3 ? AssetErrors.Missing : AssetErrors.ReadFailed,
                $"The asset root does not open ({new Win32Exception(error).Message}).");
        }
        try
        {
            var rootInfo = Information(rootHandle, "the asset root");
            if ((rootInfo.Attributes & AttributeReparsePoint) != 0 || (rootInfo.Attributes & AttributeDirectory) == 0)
                throw new AssetRefusedException(AssetErrors.UnsafePath, "The asset root is a reparse point or not a folder.");
            var rootFinal = FinalPath(rootHandle);
            if (!string.Equals(rootFinal, expectedRoot, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.UnsafePath,
                    "The asset root resolves to another folder: a link between the node's data folder and the root.");
            return (rootHandle, rootFinal);
        }
        catch
        {
            rootHandle.Dispose();
            throw;
        }
    }

    private static ConfinedFile OpenWindows(string trustedBase, IReadOnlyList<string> below, string name)
    {
        var (rootHandle, rootFinal) = OpenRootWindows(trustedBase, below);
        SafeFileHandle? file = null;
        try
        {
            var expected = rootFinal + "\\" + name;

            file = CreateFileW(expected, GenericRead, FileShare.Read, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint | FlagSequentialScan,
                IntPtr.Zero);
            if (file.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                var attributes = Attributes(expected);
                throw new AssetRefusedException(
                    attributes is { } a && (a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ? AssetErrors.UnsafePath
                    : error is 2 or 3 ? AssetErrors.Missing
                    : AssetErrors.ReadFailed,
                    $"The asset file does not open ({new Win32Exception(error).Message}).");
            }
            if (GetFileType(file) != FileTypeDisk) throw new AssetRefusedException(AssetErrors.UnsafePath, "The asset is not a disk file.");
            var info = Information(file, "the asset file");
            if ((info.Attributes & (AttributeReparsePoint | AttributeDirectory)) != 0)
                throw new AssetRefusedException(AssetErrors.UnsafePath, "The asset file is a reparse point or a folder.");
            if (info.Links != 1)
                throw new AssetRefusedException(AssetErrors.UnsafePath, $"The asset file has {info.Links} names (a hard link).");
            if (!string.Equals(FinalPath(file), expected, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.UnsafePath, "The opened asset file is not inside the asset root.");
            var opened = new ConfinedFile(rootHandle, file, (long)((ulong)info.SizeHigh << 32 | info.SizeLow), "final-path");
            file = null;
            return opened;
        }
        catch
        {
            file?.Dispose();
            rootHandle.Dispose();
            throw;
        }
    }

    /// <summary>The trusted base's final path (<c>\\?\</c> form), links at or above it followed.</summary>
    private static string BaseFinalPath(string trustedBase)
    {
        using var handle = CreateFileW(Path.GetFullPath(trustedBase), FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            OpenExisting, FlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            throw new AssetRefusedException(error is 2 or 3 ? AssetErrors.Missing : AssetErrors.ReadFailed,
                $"The node's data folder does not open ({new Win32Exception(error).Message}).");
        }
        if ((Information(handle, "the node's data folder").Attributes & AttributeDirectory) == 0)
            throw new AssetRefusedException(AssetErrors.UnsafePath, "The node's data folder is not a folder.");
        return FinalPath(handle);
    }

    private static FileAttributes? Attributes(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists || Directory.Exists(path) ? info.Attributes : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static HandleInformation Information(SafeFileHandle handle, string what)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new AssetRefusedException(AssetErrors.ReadFailed, $"Cannot read {what}'s attributes ({new Win32Exception().Message}).");
        return info;
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new AssetRefusedException(AssetErrors.ReadFailed, $"Cannot resolve an opened handle's path ({new Win32Exception().Message}).");
        return buffer.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial;
        public uint SizeHigh, SizeLow;
        public uint Links;
        public uint IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);

    // ================================================================= Linux

    private const int ReadOnly = 0;
    private const int NonBlock = 0x800;
    private const int NoControllingTty = 0x100;
    private const int CloseOnExec = 0x80000;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1, StatxNlink = 0x4, StatxSize = 0x200;
    private const int ErrorNoEntry = 2, ErrorLoop = 40, ErrorNotDirectory = 20, ErrorCrossDevice = 18;
    private const int ErrorPermission = 1, ErrorTooBig = 7, ErrorAgain = 11, ErrorInvalid = 22, ErrorNoSystemCall = 38;

    /// <summary><c>openat2</c>: one number on every architecture (the common syscall table, Linux 5.6).</summary>
    private const nint SysOpenat2 = 437;
    private const ulong ResolveNoMagicLinks = 0x02, ResolveNoSymlinks = 0x04, ResolveBeneath = 0x08;

    /// <summary><c>struct open_how</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    /// <summary><c>O_NOFOLLOW</c> and <c>O_DIRECTORY</c> differ by architecture; an architecture not listed is refused.</summary>
    internal static (int NoFollow, int Directory)? LinuxFlags() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 or Architecture.RiscV64 or Architecture.LoongArch64 => (0x20000, 0x10000),
        Architecture.Arm64 or Architecture.Arm => (0x8000, 0x4000),
        _ => null,
    };

    /// <summary>
    /// The root, opened from the base's descriptor with no symbolic link followed at any component, whose
    /// <c>/proc/self/fd</c> path is exactly the base's plus the components.
    /// </summary>
    internal static (SafeFileHandle Root, string Path, string Resolution) OpenRootLinux(string trustedBase, IReadOnlyList<string> below,
        LinuxRootWalk walk)
    {
        if (LinuxFlags() is not var (noFollow, directory))
            throw new AssetRefusedException(AssetErrors.UnsafePath, $"Confined reads are not set up for {RuntimeInformation.ProcessArchitecture}.");
        var baseFd = open(Path.GetFullPath(trustedBase), ReadOnly | directory | CloseOnExec); // the trusted base: links at or above it followed
        if (baseFd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new AssetRefusedException(error == ErrorNoEntry ? AssetErrors.Missing : AssetErrors.ReadFailed,
                $"The node's data folder does not open (errno {error}).");
        }
        SafeFileHandle rootHandle;
        string expectedRoot;
        string resolution;
        using (var baseHandle = new SafeFileHandle(baseFd, ownsHandle: true))
        {
            expectedRoot = DescriptorPath(baseFd).TrimEnd('/') + "/" + string.Join('/', below);
            (rootHandle, resolution) = OpenRootBeneath(baseFd, below, noFollow, directory, walk);
        }
        try
        {
            if (!string.Equals(DescriptorPath((int)rootHandle.DangerousGetHandle()), expectedRoot, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.UnsafePath,
                    "The asset root resolves to another folder: a link between the node's data folder and the root.");
            return (rootHandle, expectedRoot, resolution);
        }
        catch
        {
            rootHandle.Dispose();
            throw;
        }
    }

    private static ConfinedFile OpenLinux(string trustedBase, IReadOnlyList<string> below, string name, LinuxRootWalk walk)
    {
        var (rootHandle, expectedRoot, resolution) = OpenRootLinux(trustedBase, below, walk);
        var (noFollow, _) = LinuxFlags()!.Value;
        SafeFileHandle? file = null;
        try
        {
            var rootFd = (int)rootHandle.DangerousGetHandle();
            var fd = openat(rootFd, name, ReadOnly | noFollow | CloseOnExec | NonBlock | NoControllingTty);
            if (fd < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new AssetRefusedException(
                    error == ErrorLoop ? AssetErrors.UnsafePath : error == ErrorNoEntry ? AssetErrors.Missing : AssetErrors.ReadFailed,
                    $"The asset file does not open (errno {error}).");
            }
            file = new SafeFileHandle(fd, ownsHandle: true);
            var stat = new byte[256];
            if (statx(fd, "", AtEmptyPath, StatxType | StatxNlink | StatxSize, stat) != 0)
                throw new AssetRefusedException(AssetErrors.ReadFailed, $"statx failed (errno {Marshal.GetLastPInvokeError()}).");
            var mask = BitConverter.ToUInt32(stat, 0);
            var links = BitConverter.ToUInt32(stat, 16);
            var mode = BitConverter.ToUInt16(stat, 28);
            var size = BitConverter.ToUInt64(stat, 40);
            if ((mask & (StatxType | StatxNlink | StatxSize)) != (StatxType | StatxNlink | StatxSize))
                throw new AssetRefusedException(AssetErrors.ReadFailed, "statx did not report type, links and size.");
            if ((mode & 0xF000) != 0x8000) throw new AssetRefusedException(AssetErrors.UnsafePath, "The asset is not a regular file.");
            if (links != 1) throw new AssetRefusedException(AssetErrors.UnsafePath, $"The asset file has {links} names (a hard link).");
            if (!string.Equals(DescriptorPath(fd), expectedRoot + "/" + name, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetErrors.UnsafePath, "The opened asset file is not inside the asset root.");
            var opened = new ConfinedFile(rootHandle, file, checked((long)size), resolution);
            file = null;
            return opened;
        }
        catch
        {
            file?.Dispose();
            rootHandle.Dispose();
            throw;
        }
    }

    /// <summary>0 not tried yet, 1 <c>openat2</c> answers, -1 it is missing or filtered here (every later open walks).</summary>
    private static int _openat2;

    /// <summary>The root, opened from the base's descriptor with no symbolic link followed at any component.</summary>
    private static (SafeFileHandle Root, string Resolution) OpenRootBeneath(int baseFd, IReadOnlyList<string> below, int noFollow, int directory,
        LinuxRootWalk walk)
    {
        var flags = ReadOnly | directory | noFollow | CloseOnExec;
        if (walk == LinuxRootWalk.Auto && Volatile.Read(ref _openat2) >= 0)
        {
            var how = new OpenHow { Flags = (ulong)(uint)flags, Resolve = ResolveNoMagicLinks | ResolveNoSymlinks | ResolveBeneath };
            var fd = (int)syscall(SysOpenat2, baseFd, string.Join('/', below), ref how, (nuint)Marshal.SizeOf<OpenHow>());
            if (fd >= 0)
            {
                Volatile.Write(ref _openat2, 1);
                return (new SafeFileHandle(fd, ownsHandle: true), "openat2");
            }
            var error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorNoSystemCall or ErrorPermission or ErrorInvalid or ErrorTooBig or ErrorAgain)) throw RootRefused(error);
            if (error != ErrorAgain) Volatile.Write(ref _openat2, -1);
        }
        var current = new SafeFileHandle(baseFd, ownsHandle: false);
        try
        {
            foreach (var component in below)
            {
                var fd = openat((int)current.DangerousGetHandle(), component, flags);
                if (fd < 0) throw RootRefused(Marshal.GetLastPInvokeError());
                current.Dispose();
                current = new SafeFileHandle(fd, ownsHandle: true);
            }
            return (current, "walk");
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>A link (ELOOP from either way, ENOTDIR from <c>O_DIRECTORY|O_NOFOLLOW</c>, EXDEV from RESOLVE_BENEATH) is unsafe.</summary>
    private static AssetRefusedException RootRefused(int error) => new(
        error is ErrorLoop or ErrorNotDirectory or ErrorCrossDevice ? AssetErrors.UnsafePath
        : error == ErrorNoEntry ? AssetErrors.Missing
        : AssetErrors.ReadFailed,
        $"The asset root does not open below the node's data folder (errno {error}).");

    private static string DescriptorPath(int fd) =>
        new FileInfo($"/proc/self/fd/{fd}").LinkTarget
        ?? throw new AssetRefusedException(AssetErrors.ReadFailed, "/proc/self/fd does not name the opened descriptor.");

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    internal static extern int openatMode(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

    [DllImport("libc", SetLastError = true)]
    internal static extern int renameat(int fromDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, int toDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport("libc", SetLastError = true)]
    internal static extern int unlinkat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint syscall(nint number, int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);
}

/// <summary>
/// The write side of <see cref="ConfinedFile"/> (S8 product surface): a pairing's <c>files</c> folder, opened and held with
/// the same checks (no link followed below the node's data folder, final path exactly the base plus the components), in
/// which a temporary file is created new, renamed over a name and deleted, always relative to the held folder: on Linux by
/// its descriptor (<c>openat</c> with <c>O_CREAT|O_EXCL|O_NOFOLLOW</c>, <c>renameat</c>, <c>unlinkat</c>), on Windows by its
/// verified final path while the handle (held without <c>FILE_SHARE_DELETE</c>) keeps the folder from being renamed or
/// replaced. A rename or delete acts on a link itself, never its target. Every name is a plain name. What a write
/// published is checked afterwards through <see cref="ConfinedFile.Open"/>.
/// </summary>
public sealed class ConfinedFolder : IDisposable
{
    private const int WriteOnly = 0x1, Create = 0x40, Exclusive = 0x80, CloseOnExec = 0x80000;

    private readonly SafeFileHandle _root;
    private readonly string _path;

    private ConfinedFolder(SafeFileHandle root, string path)
    {
        _root = root;
        _path = path;
    }

    public static ConfinedFolder Open(string trustedBase, IReadOnlyList<string> below)
    {
        if (string.IsNullOrEmpty(trustedBase) || below.Count == 0 || !below.All(ConfinedFile.IsPlainName))
            throw new ArgumentException("The folder is plain folder names below a base.", nameof(below));
        if (OperatingSystem.IsWindows())
        {
            var (root, final) = ConfinedFile.OpenRootWindows(trustedBase, below);
            return new ConfinedFolder(root, final);
        }
        if (OperatingSystem.IsLinux())
        {
            var (root, path, _) = ConfinedFile.OpenRootLinux(trustedBase, below, ConfinedFile.LinuxRootWalk.Auto);
            return new ConfinedFolder(root, path);
        }
        throw new AssetRefusedException(AssetErrors.UnsafePath, "Confined asset writes exist on Windows and Linux only.");
    }

    /// <summary>A new file, owner-only on Linux (0600); refused when the name exists (a link included).</summary>
    public FileStream CreateNew(string name)
    {
        Check(name);
        if (OperatingSystem.IsWindows())
            return new FileStream(_path + "\\" + name, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            });
        var noFollow = ConfinedFile.LinuxFlags()!.Value.NoFollow;
        var fd = ConfinedFile.openatMode(RootFd, name, WriteOnly | Create | Exclusive | noFollow | CloseOnExec, 0x180);
        if (fd < 0)
            throw new AssetRefusedException(AssetErrors.WriteFailed, $"The temporary file does not open (errno {Marshal.GetLastPInvokeError()}).");
        return new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Write);
    }

    /// <summary>Renames <paramref name="from"/> over <paramref name="to"/>, both in this folder (atomic on one volume).</summary>
    public void Replace(string from, string to)
    {
        Check(from);
        Check(to);
        if (OperatingSystem.IsWindows())
        {
            // The temporary was written and flushed moments ago: a scan of it (or of the file it replaces) is waited out.
            TransientFileLocks.Retry(() => File.Move(_path + "\\" + from, _path + "\\" + to, overwrite: true), TransientFileLocks.SmallFile);
            return;
        }
        if (ConfinedFile.renameat(RootFd, from, RootFd, to) != 0)
            throw new AssetRefusedException(AssetErrors.WriteFailed, $"The file could not be published (errno {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>Deletes <paramref name="name"/> (a link itself, never its target): true when it is gone, absent before included.</summary>
    public bool Delete(string name)
    {
        Check(name);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var path = _path + "\\" + name;
                if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false;
                if (Directory.Exists(path)) Directory.Delete(path);
                else TransientFileLocks.Retry(() => File.Delete(path), TransientFileLocks.SmallFile);
                return !File.Exists(path) && !Directory.Exists(path);
            }
            if (ConfinedFile.unlinkat(RootFd, name, 0) == 0) return true;
            return Marshal.GetLastPInvokeError() == 2; // ENOENT
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private int RootFd => (int)_root.DangerousGetHandle();

    private static void Check(string name)
    {
        if (!ConfinedFile.IsPlainName(name)) throw new AssetRefusedException(AssetErrors.IdInvalid, "The name is not a plain file name.");
    }

    public void Dispose() => _root.Dispose();
}
