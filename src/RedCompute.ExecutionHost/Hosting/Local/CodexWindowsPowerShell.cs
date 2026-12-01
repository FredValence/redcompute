using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RedCompute.Core.Storage;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>
/// Gives persistent Windows Codex sessions a native PowerShell when the first pwsh on PATH is
/// the Store alias. The legacy sandbox cannot directly spawn that alias. Keep the existing sandbox
/// and the rest of PATH, including application aliases used by other tools.
/// </summary>
public static class CodexWindowsPowerShell
{
    // Microsoft publishes the ZIP digests on the PowerShell v7.7.0 release page.
    private const string Version = "7.7.0";
    private const long MaxArchiveBytes = 256 * 1024 * 1024;
    private static readonly HttpClient Downloads = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    /// <summary>Prepare the process environment for a Windows Codex session on the local executor.</summary>
    public static Task<IReadOnlyDictionary<string, string>?> PrepareAsync(
        IExecutionHost host, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        // Provision on the executor itself. Node sessions run the provider with their local host.
        if (!host.Platform.IsWindows || host is not LocalExecutionHost)
            return Task.FromResult(environment);

        var programFiles = host.Platform.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var installed = string.IsNullOrEmpty(programFiles)
            ? null
            : Path.Combine(programFiles, "PowerShell", "7");
        return PrepareAsync(
            environment, host.Platform.GetEnvironmentVariable("PATH"), installed,
            token => ProvisionAsync(ComputeStorage.Current.CodexPowerShellCache, token), ct);
    }

    internal static async Task<IReadOnlyDictionary<string, string>?> PrepareAsync(
        IReadOnlyDictionary<string, string>? environment, string? inheritedPath, string? installed,
        Func<CancellationToken, Task<string>> provision, CancellationToken ct)
    {
        var path = inheritedPath ?? "";
        if (environment is not null)
            foreach (var (key, value) in environment)
                if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                    path = value;

        var first = path.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => directory.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, "pwsh.exe"))
            .FirstOrDefault(File.Exists);
        if (first is null || !IsStorePowerShell(first))
            return environment;

        var directory = installed is not null && IsNativePowerShell(installed)
            ? installed
            : await provision(ct);
        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (environment is not null)
            foreach (var (key, value) in environment)
                overlay[key] = value;
        overlay["PATH"] = directory + ";" + path;
        return overlay;
    }

    private static bool IsStorePowerShell(string executable)
    {
        var components = executable.Split('\\', '/');
        var windowsApps = Array.FindIndex(components, part => part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase));
        if (windowsApps < 0 || windowsApps == components.Length - 1)
            return false;

        var package = components[windowsApps + 1];
        return package.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
            || package.StartsWith("Microsoft.PowerShell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNativePowerShell(string directory)
    {
        var executable = new FileInfo(Path.Combine(directory, "pwsh.exe"));
        return executable.Exists && executable.Length > 0
            && (executable.Attributes & FileAttributes.ReparsePoint) == 0
            && File.Exists(Path.Combine(directory, "pwsh.dll"));
    }

    private static async Task<string> ProvisionAsync(string root, CancellationToken ct)
    {
        var (architecture, sha256) = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => ("x64", "7C74E03B20A75B59715847439D046A6214B1863EE79B187872980F139BB4A05F"),
            Architecture.Arm64 => ("arm64", "5DC7440CD98F0BA786A44D7DB9205DF5058474FD4DB143CAF7171E8375F34F75"),
            Architecture.X86 => ("x86", "1723B1EF5FF7791A77638F05B48168331DF84F51C19FBEC7A1321FE924F3463B"),
            _ => throw new InvalidOperationException("No native PowerShell package is available for this Codex host."),
        };
        var target = Path.Combine(root, $"{Version}-win-{architecture}");
        if (IsNativePowerShell(target))
            return target;

        await InstallGate.WaitAsync(ct);
        try
        {
            if (IsNativePowerShell(target))
                return target;
            using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            downloadTimeout.CancelAfter(TimeSpan.FromMinutes(2));
            Directory.CreateDirectory(root);
            var stage = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var archive = Path.Combine(stage, "powershell.zip");
                var unpacked = Path.Combine(stage, "runtime");
                var url = new Uri($"https://github.com/PowerShell/PowerShell/releases/download/v{Version}/PowerShell-{Version}-win-{architecture}.zip");
                await DownloadAsync(url, archive, sha256, downloadTimeout.Token);
                ZipFile.ExtractToDirectory(archive, unpacked);
                if (!IsNativePowerShell(unpacked))
                    throw new InvalidDataException("Microsoft's PowerShell archive did not contain a runnable PowerShell 7 installation.");
                ct.ThrowIfCancellationRequested();
                try
                {
                    Directory.Move(unpacked, target);
                }
                catch (IOException) when (IsNativePowerShell(target))
                {
                    // Another service instance published the complete directory first.
                }
                return target;
            }
            finally
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "Codex needs an unpackaged PowerShell 7 on this Windows host. RedCompute could not prepare its copy. "
                + $"Check access to Microsoft's PowerShell download and retry. {ex.Message}", ex);
        }
        finally
        {
            InstallGate.Release();
        }
    }

    private static async Task DownloadAsync(Uri url, string archive, string sha256, CancellationToken ct)
    {
        using var response = await Downloads.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps
            || response.Content.Headers.ContentLength > MaxArchiveBytes)
            throw new InvalidDataException("The PowerShell download has an unexpected URL or size.");

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(archive);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += count;
            if (total > MaxArchiveBytes)
                throw new InvalidDataException("The PowerShell download exceeds the allowed size.");
            hash.AppendData(buffer, 0, count);
            await file.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (Convert.ToHexString(hash.GetHashAndReset()) != sha256)
            throw new InvalidDataException("The PowerShell download does not match Microsoft's published SHA-256.");
    }
}
