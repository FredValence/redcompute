namespace RedCompute.App;

/// <summary>
/// This process admitted as the one RedCompute on the machine.
/// </summary>
/// <remarks>
/// There is no release. The operating system frees the admission when the process is gone, which is
/// the only moment none of its threads can still stamp, store or publish a transcript event. A stop
/// that timed out, that threw, or that returned while a provider was still winding down is not that
/// moment: giving the admission back there let a successor run beside a live predecessor on one
/// database. A RedCompute that fails to end therefore keeps the next one out until it is killed.
/// </remarks>
internal sealed class HostInstance
{
    internal const string RedComputeName = @"Global\RedCompute_SingleInstance";

    // Rooted for the life of the process: a collected Mutex closes its handle, and with the last
    // handle gone the name is free for a successor.
    private static readonly List<HostInstance> Admitted = [];

    private readonly Mutex _mutex;

    private HostInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>
    /// Admits this process under <paramref name="name"/>, or returns null when another live process
    /// already holds it.
    /// </summary>
    public static HostInstance? TryEnter(string name)
    {
        var mutex = new Mutex(true, name, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }

        var instance = new HostInstance(mutex);
        lock (Admitted) Admitted.Add(instance);
        return instance;
    }

    /// <summary>
    /// The headless host's whole run under this admission: start, wait for the stop signal, stop.
    /// A failure of <paramref name="start"/> or <paramref name="stop"/> is thrown to the caller, and
    /// the admission stays with the process either way.
    /// </summary>
    public void RunUntilStopped(Func<Task> start, Func<string> waitForStop, Func<Task> stop, Action<string> log)
    {
        start().GetAwaiter().GetResult();
        log($"[App] {waitForStop()} received, shutting down");
        stop().GetAwaiter().GetResult();
    }
}
