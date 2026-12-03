using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>A confined open refused or failed: an <see cref="AssetReadErrors"/> code and a sentence for the local log.</summary>
public sealed class AssetRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// One file opened inside an asset root by handle (S8 R1; Storage Audit 3 finding 1: check the opened file, not only a
/// path before the open). The root is held open while the file is opened and checked:
/// <list type="bullet">
/// <item>Windows: the root is opened without following a reparse point (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>) and must
/// be a plain directory; it is held without <c>FILE_SHARE_DELETE</c>, so it cannot be renamed or replaced meanwhile. The
/// file is opened the same way, by the root's final path, sharing only reads (no writer, rename or delete while it is
/// held); the opened handle must be a plain file, not a reparse point, with one link, and its final path must be exactly
/// the root's final path plus the name.</item>
/// <item>Linux: the root is opened with <c>O_DIRECTORY|O_NOFOLLOW</c> and the file with <c>openat(root, name,
/// O_NOFOLLOW)</c>, so no symbolic link is followed at either; <c>statx</c> of the opened descriptor must say a regular
/// file with one link, and its <c>/proc/self/fd</c> path must be exactly the root's plus the name.</item>
/// </list>
/// The name is already the kernel's asset-id grammar (no separator, <c>..</c>, stream or 8.3 alias).
/// </summary>
public sealed class ConfinedFile : IDisposable
{
    private readonly SafeFileHandle _root;

    private ConfinedFile(SafeFileHandle root, SafeFileHandle file, long length)
    {
        _root = root;
        Handle = file;
        Length = length;
    }

    public SafeFileHandle Handle { get; }

    /// <summary>The size the opened handle reports.</summary>
    public long Length { get; }

    public bool IsDisposed => Handle.IsClosed;

    public static ConfinedFile Open(string root, string name)
    {
        if (!AssetIds.IsAssetId(name)) throw new AssetRefusedException(AssetReadErrors.IdInvalid, "The name is not an asset id.");
        if (OperatingSystem.IsWindows()) return OpenWindows(root, name);
        if (OperatingSystem.IsLinux()) return OpenLinux(root, name);
        throw new AssetRefusedException(AssetReadErrors.UnsafePath, "Confined asset reads exist on Windows and Linux only.");
    }

    /// <summary>
    /// Reads the whole file into memory, at most <paramref name="maxBytes"/>: a file that holds more fails, so what the
    /// caller hashes is all the file had.
    /// </summary>
    public byte[] ReadAll(long maxBytes)
    {
        if (Length > maxBytes) throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, $"The file has {Length} bytes, not {maxBytes}.");
        var buffer = new byte[checked((int)maxBytes + 1)];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(Handle, buffer.AsSpan(total), total);
            if (read == 0) break;
            total += read;
        }
        if (total > maxBytes) throw new AssetRefusedException(AssetReadErrors.IntegrityMismatch, $"The file holds more than {maxBytes} bytes.");
        return buffer.AsSpan(0, total).ToArray();
    }

    public void Dispose()
    {
        Handle.Dispose();
        _root.Dispose();
    }

    // ================================================================= Windows

    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const uint FlagSequentialScan = 0x08000000;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeReparsePoint = 0x400;
    private const uint FileTypeDisk = 1;

    private static ConfinedFile OpenWindows(string root, string name)
    {
        var rootHandle = CreateFileW(Path.GetFullPath(root), FileReadAttributes, FileShare.Read | FileShare.Write, IntPtr.Zero, OpenExisting,
            FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
        if (rootHandle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            rootHandle.Dispose();
            throw new AssetRefusedException(error is 2 or 3 ? AssetReadErrors.Missing : AssetReadErrors.ReadFailed,
                $"The asset root does not open ({new Win32Exception(error).Message}).");
        }
        SafeFileHandle? file = null;
        try
        {
            var rootInfo = Information(rootHandle, "the asset root");
            if ((rootInfo.Attributes & AttributeReparsePoint) != 0 || (rootInfo.Attributes & AttributeDirectory) == 0)
                throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The asset root is a reparse point or not a folder.");
            var rootFinal = FinalPath(rootHandle);
            var expected = rootFinal + "\\" + name;

            file = CreateFileW(expected, GenericRead, FileShare.Read, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint | FlagSequentialScan,
                IntPtr.Zero);
            if (file.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                var attributes = Attributes(Path.Combine(root, name));
                throw new AssetRefusedException(
                    attributes is { } a && (a & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ? AssetReadErrors.UnsafePath
                    : error is 2 or 3 ? AssetReadErrors.Missing
                    : AssetReadErrors.ReadFailed,
                    $"The asset file does not open ({new Win32Exception(error).Message}).");
            }
            if (GetFileType(file) != FileTypeDisk) throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The asset is not a disk file.");
            var info = Information(file, "the asset file");
            if ((info.Attributes & (AttributeReparsePoint | AttributeDirectory)) != 0)
                throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The asset file is a reparse point or a folder.");
            if (info.Links != 1)
                throw new AssetRefusedException(AssetReadErrors.UnsafePath, $"The asset file has {info.Links} names (a hard link).");
            if (!string.Equals(FinalPath(file), expected, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The opened asset file is not inside the asset root.");
            var opened = new ConfinedFile(rootHandle, file, (long)((ulong)info.SizeHigh << 32 | info.SizeLow));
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
            throw new AssetRefusedException(AssetReadErrors.ReadFailed, $"Cannot read {what}'s attributes ({new Win32Exception().Message}).");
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
            throw new AssetRefusedException(AssetReadErrors.ReadFailed, $"Cannot resolve an opened handle's path ({new Win32Exception().Message}).");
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
    private const int ErrorNoEntry = 2, ErrorLoop = 40, ErrorNotDirectory = 20;

    /// <summary><c>O_NOFOLLOW</c> and <c>O_DIRECTORY</c> differ by architecture; an architecture not listed is refused.</summary>
    private static (int NoFollow, int Directory)? LinuxFlags() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 or Architecture.RiscV64 or Architecture.LoongArch64 => (0x20000, 0x10000),
        Architecture.Arm64 or Architecture.Arm => (0x8000, 0x4000),
        _ => null,
    };

    private static ConfinedFile OpenLinux(string root, string name)
    {
        if (LinuxFlags() is not var (noFollow, directory))
            throw new AssetRefusedException(AssetReadErrors.UnsafePath, $"Confined reads are not set up for {RuntimeInformation.ProcessArchitecture}.");
        var rootFd = open(Path.GetFullPath(root), ReadOnly | directory | noFollow | CloseOnExec);
        if (rootFd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new AssetRefusedException(
                error is ErrorLoop or ErrorNotDirectory ? AssetReadErrors.UnsafePath : error == ErrorNoEntry ? AssetReadErrors.Missing : AssetReadErrors.ReadFailed,
                $"The asset root does not open (errno {error}).");
        }
        var rootHandle = new SafeFileHandle(rootFd, ownsHandle: true);
        SafeFileHandle? file = null;
        try
        {
            var rootPath = DescriptorPath(rootFd);
            var fd = openat(rootFd, name, ReadOnly | noFollow | CloseOnExec | NonBlock | NoControllingTty);
            if (fd < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new AssetRefusedException(
                    error == ErrorLoop ? AssetReadErrors.UnsafePath : error == ErrorNoEntry ? AssetReadErrors.Missing : AssetReadErrors.ReadFailed,
                    $"The asset file does not open (errno {error}).");
            }
            file = new SafeFileHandle(fd, ownsHandle: true);
            var stat = new byte[256];
            if (statx(fd, "", AtEmptyPath, StatxType | StatxNlink | StatxSize, stat) != 0)
                throw new AssetRefusedException(AssetReadErrors.ReadFailed, $"statx failed (errno {Marshal.GetLastPInvokeError()}).");
            var mask = BitConverter.ToUInt32(stat, 0);
            var links = BitConverter.ToUInt32(stat, 16);
            var mode = BitConverter.ToUInt16(stat, 28);
            var size = BitConverter.ToUInt64(stat, 40);
            if ((mask & (StatxType | StatxNlink | StatxSize)) != (StatxType | StatxNlink | StatxSize))
                throw new AssetRefusedException(AssetReadErrors.ReadFailed, "statx did not report type, links and size.");
            if ((mode & 0xF000) != 0x8000) throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The asset is not a regular file.");
            if (links != 1) throw new AssetRefusedException(AssetReadErrors.UnsafePath, $"The asset file has {links} names (a hard link).");
            if (!string.Equals(DescriptorPath(fd), rootPath.TrimEnd('/') + "/" + name, StringComparison.Ordinal))
                throw new AssetRefusedException(AssetReadErrors.UnsafePath, "The opened asset file is not inside the asset root.");
            var opened = new ConfinedFile(rootHandle, file, checked((long)size));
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

    private static string DescriptorPath(int fd) =>
        new FileInfo($"/proc/self/fd/{fd}").LinkTarget
        ?? throw new AssetRefusedException(AssetReadErrors.ReadFailed, "/proc/self/fd does not name the opened descriptor.");

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);
}
