using RedCompute.Core.Hardware;

namespace RedCompute.PluginSdk.Hosting.Local;

internal sealed partial class LocalHardware
{
    public DiskCapacity? ReadDiskCapacity()
    {
        try
        {
            IEnumerable<DriveInfo> drives = OperatingSystem.IsWindows()
                ? DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed)
                : OperatingSystem.IsLinux() ? LinuxDrives() : [];
            ulong total = 0, free = 0;
            foreach (var drive in drives)
            {
                try
                {
                    var size = drive.TotalSize;
                    var available = drive.TotalFreeSpace;
                    if (size <= 0 || available < 0 || available > size) continue;
                    total += (ulong)size;
                    free += (ulong)available;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return total == 0 ? null : new DiskCapacity(total, free);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<DriveInfo> LinuxDrives()
    {
        // mountinfo identifies bind mounts by their device number. Skip network and pseudo
        // filesystems, plus loop-mounted images such as snaps. Overlay root covers containers.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in File.ReadLines("/proc/self/mountinfo"))
        {
            var separator = mount.IndexOf(" - ", StringComparison.Ordinal);
            if (separator < 0) continue;
            var fields = mount[..separator].Split(' ');
            var detail = mount[(separator + 3)..].Split(' ');
            if (fields.Length < 5 || detail.Length < 2) continue;
            var path = fields[4];
            var (type, source) = (detail[0], detail[1]);
            var block = source.StartsWith("/dev/", StringComparison.Ordinal)
                && !source.StartsWith("/dev/loop", StringComparison.Ordinal);
            if (!block && type != "zfs" && !(type == "overlay" && path == "/")) continue;

            var device = type switch
            {
                "btrfs" => source,
                "zfs" => source.Split('/')[0],
                _ => fields[2],
            };
            if (seen.Add(device))
                yield return new DriveInfo(path.Replace(@"\040", " ").Replace(@"\011", "\t")
                    .Replace(@"\012", "\n").Replace(@"\134", "\\"));
        }
    }
}
