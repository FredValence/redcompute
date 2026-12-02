using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.App.Tests;

/// <summary>
/// A real host process whose <see cref="ContainmentEnd"/> is set by the test, standing in for a Linux session
/// whose cgroup reached its memory ceiling: the host knows that before it raises <c>Exited</c>, so a test sets it
/// first and then kills the process.
/// </summary>
internal sealed class MemoryEndedProcess(IHostProcess inner) : IHostProcess
{
    public const long LimitBytes = 512L * 1024 * 1024;

    public ContainmentEnd? ContainmentEnd { get; set; }

    /// <summary>What the host reports for a session its memory ceiling ended.</summary>
    public void EndedForMemory() => ContainmentEnd = new ContainmentEnd(
        ContainmentEndKind.MemoryLimit, LimitBytes,
        RedCompute.Core.Sessions.SessionStopReasons.MemoryLimitMessage(LimitBytes));

    public static string Sentence => RedCompute.Core.Sessions.SessionStopReasons.MemoryLimitMessage(LimitBytes);

    public string NodeId => inner.NodeId;
    public int Id => inner.Id;
    public DateTime StartTimeUtc => inner.StartTimeUtc;
    public long CreatedUtcTicks => inner.CreatedUtcTicks;
    public StreamWriter StandardInput => inner.StandardInput;
    public StreamReader StandardOutput => inner.StandardOutput;
    public StreamReader StandardError => inner.StandardError;
    public void BeginOutputReadLine() => inner.BeginOutputReadLine();
    public void BeginErrorReadLine() => inner.BeginErrorReadLine();

    public event Action<string?>? OutputLine
    {
        add => inner.OutputLine += value;
        remove => inner.OutputLine -= value;
    }

    public event Action<string?>? ErrorLine
    {
        add => inner.ErrorLine += value;
        remove => inner.ErrorLine -= value;
    }

    public bool EnableRaisingEvents { get => inner.EnableRaisingEvents; set => inner.EnableRaisingEvents = value; }

    public event EventHandler? Exited
    {
        add => inner.Exited += value;
        remove => inner.Exited -= value;
    }

    public bool HasExited => inner.HasExited;
    public int ExitCode => inner.ExitCode;
    public void Kill(bool entireProcessTree) => inner.Kill(entireProcessTree);
    public bool WaitForExit(int milliseconds) => inner.WaitForExit(milliseconds);
    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => inner.WaitForExitAsync(cancellationToken);
    public void Dispose() => inner.Dispose();
}
