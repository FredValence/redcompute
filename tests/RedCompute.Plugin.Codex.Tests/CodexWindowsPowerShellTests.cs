using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

public sealed class CodexWindowsPowerShellTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("codex-shell-").FullName;

    [Fact]
    public async Task Store_alias_uses_an_existing_native_install_and_keeps_the_rest_of_the_environment()
    {
        var alias = PowerShellDirectory("WindowsApps", native: false);
        var installed = PowerShellDirectory("PowerShell 7", native: true);
        var path = alias + ";" + Path.Combine(_root, "other tools");
        var environment = new Dictionary<string, string> { ["Path"] = path, ["CODEX_HOME"] = _root };

        var resolved = await CodexWindowsPowerShell.PrepareAsync(
            environment, inheritedPath: installed, installed, UnexpectedProvision, CancellationToken.None);

        Assert.NotNull(resolved);
        Assert.Equal(installed + ";" + path, resolved["PATH"]);
        Assert.Equal(_root, resolved["CODEX_HOME"]);
        Assert.Equal(path, environment["Path"]);
    }

    [Theory]
    [InlineData("WindowsApps")]
    [InlineData("WindowsApps/Microsoft.PowerShell_7.7.0.0_x64__8wekyb3d8bbwe")]
    public async Task Store_only_path_provisions_and_prefers_the_private_runtime(string storePath)
    {
        var alias = PowerShellDirectory(storePath, native: false);
        var managed = PowerShellDirectory("managed runtime", native: true);
        using var cancellation = new CancellationTokenSource();
        var count = 0;

        var resolved = await CodexWindowsPowerShell.PrepareAsync(
            null, alias, installed: null, token =>
            {
                Assert.Equal(cancellation.Token, token);
                count++;
                return Task.FromResult(managed);
            }, cancellation.Token);

        Assert.Equal(1, count);
        Assert.Equal(managed + ";" + alias, resolved?["PATH"]);
    }

    [Fact]
    public async Task Native_path_winner_preserves_existing_resolution()
    {
        var alias = PowerShellDirectory("WindowsApps", native: false);
        var native = PowerShellDirectory("PowerShell 7", native: true);
        var environment = new Dictionary<string, string> { ["PATH"] = native + ";" + alias };

        var resolved = await CodexWindowsPowerShell.PrepareAsync(
            environment, inheritedPath: null, installed: null, UnexpectedProvision, CancellationToken.None);

        Assert.Same(environment, resolved);
    }

    [Fact]
    public async Task Bundled_powerShell_under_another_app_package_is_left_alone()
    {
        var native = PowerShellDirectory("WindowsApps/OpenAI.CodexRuntime/dependencies/powershell", native: true);

        Assert.Null(await CodexWindowsPowerShell.PrepareAsync(
            null, native, installed: null, UnexpectedProvision, CancellationToken.None));
    }

    [Fact]
    public async Task WindowsApps_directory_without_a_powershell_alias_needs_no_repair()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "WindowsApps")).FullName;

        Assert.Null(await CodexWindowsPowerShell.PrepareAsync(
            null, directory, installed: null, UnexpectedProvision, CancellationToken.None));
    }

    private string PowerShellDirectory(string name, bool native)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "pwsh.exe"), native ? "native marker" : "");
        if (native)
            File.WriteAllText(Path.Combine(directory, "pwsh.dll"), "native marker");
        return directory;
    }

    private static Task<string> UnexpectedProvision(CancellationToken _) =>
        throw new InvalidOperationException("A PowerShell download was not expected.");

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
