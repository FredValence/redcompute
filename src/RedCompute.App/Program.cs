#if !WINDOWS
using System.Runtime.InteropServices;

namespace RedCompute.App;

// Headless entry point for non-Windows hosts. Windows uses the WPF App instead; both drive
// the same RedComputeHost lifecycle. SIGINT and SIGTERM run the same graceful shutdown as
// WPF's OnExit, then the process exits 0.
public static class Program
{
    public static int Main(string[] args)
    {
        if (!StorageStartupCheck.Run())
            return RedCompute.Core.Storage.ComputeStorage.ConfigurationErrorExitCode;

        if (JobDatabaseSnapshotCommand.IsInvocation(args))
            return JobDatabaseSnapshotCommand.RunAsync(args).GetAwaiter().GetResult();

        var instance = RedComputeHost.TryEnterSingleInstance();
        if (instance is null)
            return RedComputeHost.SecondInstanceExitCode;

        var shutdown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Request(PosixSignalContext context)
        {
            // Keep the runtime from terminating immediately; shutdown runs below.
            context.Cancel = true;
            shutdown.TrySetResult(context.Signal.ToString());
        }

        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Request);
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Request);

        instance.RunUntilStopped(
            () => RedComputeHost.StartAsync(args),
            () => shutdown.Task.GetAwaiter().GetResult(),
            RedComputeHost.StopAsync,
            message => RedComputeHost.Log(message));
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [App] Shutdown complete");
        return 0;
    }
}
#endif
