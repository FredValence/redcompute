using System.Collections.Concurrent;
using Xunit;

namespace RedCompute.App.Tests;

// One RedCompute per machine is what lets one process own the transcript sequence allocator of a database.
// Both entry points used to give the admission back by hand at exit: after a stop that timed out, that threw,
// or that returned while a provider was still winding down, a successor could start beside a predecessor whose
// threads were still running (journal 2026-11-28, 578b9fde). The admission now lasts as long as the process.
//
// Each test stands for one predecessor process: it is admitted under a unique name, goes through one exit
// path, and a successor then runs the admission predicate itself, `new Mutex(true, name, out createdNew)`,
// on its own thread. The same predicate between real processes, on Windows and Linux, including after an
// abort and a kill, is recorded with the journal entry.
public sealed class HostInstanceTests
{
    private static string UniqueName() => $@"Global\RedComputeTest_{Guid.NewGuid():N}";

    /// <summary>What a second RedCompute does at startup, from a thread of its own.</summary>
    private static bool SuccessorIsAdmitted(string name)
    {
        var admitted = false;
        var successor = new Thread(() =>
        {
            using var mutex = new Mutex(true, name, out bool createdNew);
            admitted = createdNew;
            if (createdNew) mutex.ReleaseMutex();
        });
        successor.Start();
        successor.Join();
        return admitted;
    }

    [Fact]
    public void A_second_instance_is_refused_for_as_long_as_the_first_is_admitted()
    {
        var name = UniqueName();
        Assert.True(SuccessorIsAdmitted(name));

        // Admitted on a thread that ends at once, as a shell thread may; the process is what holds it.
        HostInstance? first = null;
        var owner = new Thread(() => first = HostInstance.TryEnter(name));
        owner.Start();
        owner.Join();
        Assert.NotNull(first);

        Assert.Null(HostInstance.TryEnter(name));
        Assert.False(SuccessorIsAdmitted(name));

        // Nothing in the host keeps a reference: the admission must not depend on one.
        first = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(SuccessorIsAdmitted(name));
    }

    [Fact]
    public void A_headless_stop_that_throws_is_thrown_and_leaves_the_admission_held()
    {
        var name = UniqueName();
        var first = HostInstance.TryEnter(name);
        Assert.NotNull(first);
        var failure = new InvalidOperationException("synthetic stop failure");

        var thrown = Assert.Throws<InvalidOperationException>(() => first.RunUntilStopped(
            start: () => Task.CompletedTask,
            waitForStop: () => "SIGTERM",
            stop: () => Task.FromException(failure),
            log: _ => { }));

        Assert.Same(failure, thrown);
        // The providers the failed stop never reached may still be streaming in this process.
        Assert.False(SuccessorIsAdmitted(name));
    }

    [Fact]
    public void A_headless_run_starts_waits_then_stops_and_leaves_the_admission_held()
    {
        var name = UniqueName();
        var first = HostInstance.TryEnter(name);
        Assert.NotNull(first);
        var order = new List<string>();

        first.RunUntilStopped(
            start: () => { order.Add("start"); return Task.CompletedTask; },
            waitForStop: () => { order.Add("wait"); return "SIGINT"; },
            stop: async () => { await Task.Yield(); order.Add("stop"); },
            log: message => order.Add(message));

        Assert.Equal(["start", "wait", "[App] SIGINT received, shutting down", "stop"], order);
        // A stop that returned is not a process that ended: remote providers get 15 s and are then left behind.
        Assert.False(SuccessorIsAdmitted(name));
    }

    [Fact]
    public void A_headless_start_that_throws_is_thrown_without_a_stop_and_leaves_the_admission_held()
    {
        var name = UniqueName();
        var first = HostInstance.TryEnter(name);
        Assert.NotNull(first);
        var failure = new InvalidOperationException("synthetic start failure");
        var stopped = false;

        var thrown = Assert.Throws<InvalidOperationException>(() => first.RunUntilStopped(
            start: () => Task.FromException(failure),
            waitForStop: () => throw new InvalidOperationException("a failed start does not wait"),
            stop: () => { stopped = true; return Task.CompletedTask; },
            log: _ => { }));

        Assert.Same(failure, thrown);
        Assert.False(stopped);
        Assert.False(SuccessorIsAdmitted(name));
    }

    // The Windows shell's exit is HostThreads.WaitOffCaller and nothing after it.
    [Fact]
    public void A_bounded_stop_that_times_out_or_fails_leaves_the_admission_held()
    {
        var name = UniqueName();
        Assert.NotNull(HostInstance.TryEnter(name));
        var reports = new ConcurrentQueue<string>();

        var hung = HostThreads.WaitOffCaller(() => new TaskCompletionSource().Task,
            TimeSpan.FromMilliseconds(200), reports.Enqueue);
        Assert.False(hung);
        Assert.False(SuccessorIsAdmitted(name));

        HostThreads.WaitOffCaller(() => Task.FromException(new InvalidOperationException("synthetic stop failure")),
            TimeSpan.FromSeconds(10), reports.Enqueue);
        Assert.Contains("synthetic stop failure", reports.Last());
        Assert.False(SuccessorIsAdmitted(name));
    }
}
