using System.Diagnostics;
using System.Reflection;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using RedCompute.Plugin.OpenCode;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// When the host says a session's cgroup memory ceiling ended it (<c>IHostProcess.ContainmentEnd</c>), the Codex and
/// OpenCode exit handlers end it as Stopped with <c>memory_limit</c> (never Error, which the presence heartbeat
/// resumes), fail the job and the turn with the sentence, and put one error event in the transcript. Any other exit
/// is exactly what it was. The Claude handler's tests are in <see cref="ClaudeTextPhaseTests"/>.
/// </summary>
public sealed class MemoryLimitExitTests : IDisposable
{
    private readonly List<Process> _processes = [];
    private readonly RecordingJobs _jobs = new();

    private MemoryEndedProcess StartProcess()
    {
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = TestProcesses.StdinSink, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        _processes.Add(process);
        return new MemoryEndedProcess(HostSeams.Wrap(process)!);
    }

    // ---- Codex ----------------------------------------------------------------------------------

    private sealed class CodexRig
    {
        public required CodexInteractiveService Service { get; init; }
        public required CodexStore Store { get; init; }
        public required object Session { get; init; }
        public required CodexSessionInfo Info { get; init; }
        public required MemoryEndedProcess Process { get; init; }
        public List<(string Reason, string? Extra)> Ended { get; } = [];
        public List<CodexStreamEvent> Live { get; } = [];
        public required List<string> Log { get; init; }
    }

    private CodexRig CodexSession(string status)
    {
        var store = new CodexStore();
        var log = new List<string>();
        var service = new CodexInteractiveService(new CodexConfig(), store, null!, null!, _jobs, null!, null!, () => null,
            (line, _) => { lock (log) log.Add(line); });
        var process = StartProcess();
        var info = new CodexSessionInfo
        {
            Id = "codex-session", ProjectName = "Test", ProjectPath = ".", ThreadId = "thread-1", Status = status,
            UserId = "owner", Title = "Memory", JobId = Guid.NewGuid(),
            LastTurnOutcome = status == "Idle" ? SessionTurnOutcomes.Completed : null,
        };
        var sessionType = typeof(CodexInteractiveService).GetNestedType("ManagedSession", BindingFlags.NonPublic)!;
        var session = Activator.CreateInstance(sessionType, nonPublic: true)!;
        sessionType.GetProperty("Info")!.SetValue(session, info);
        var connection = (CodexAppServerConnection)Activator.CreateInstance(typeof(CodexAppServerConnection),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [process, (Action<string, Guid?>)((_, _) => { })], null)!;
        sessionType.GetProperty("Connection")!.SetValue(session, connection);
        var sessions = typeof(CodexInteractiveService).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, ["codex-session", session]);

        var rig = new CodexRig { Service = service, Store = store, Session = session, Info = info, Process = process, Log = log };
        service.StreamEvent += (_, e) => { lock (rig.Live) rig.Live.Add(e); };
        service.SessionEnded += (id, reason) => { lock (rig.Ended) rig.Ended.Add((reason, null)); };
        return rig;
    }

    private static void CodexExit(CodexRig rig, int code)
        => typeof(CodexInteractiveService).GetMethod("OnExited", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(rig.Service, ["codex-session", code]);

    [Theory]
    [InlineData("Idle")]
    [InlineData("Active")]
    public void Codex_a_memory_end_stops_the_session_as_memory_limit_in_both_branches(string status)
    {
        var rig = CodexSession(status);
        rig.Process.EndedForMemory();

        CodexExit(rig, 137);

        Assert.Equal("Stopped", rig.Info.Status);
        Assert.Equal(SessionStopReasons.MemoryLimit, rig.Info.StopReason);
        Assert.NotNull(rig.Info.StoppedAt);
        Assert.Null(rig.Info.ProcessId);
        Assert.False(SessionStopReasons.IsAutoResumable(rig.Info.StopReason));
        var error = Assert.Single(rig.Store.Messages, m => m.EventType == "error");
        Assert.Equal(MemoryEndedProcess.Sentence, error.Content);
        Assert.Single(rig.Live, e => e.Type == "error" && e.Content == MemoryEndedProcess.Sentence);
        Assert.Equal(rig.Info.JobId, Assert.Single(_jobs.Failures).Id);
        Assert.Equal(MemoryEndedProcess.Sentence, _jobs.Failures[0].Message);
        Assert.Equal("exited:137", Assert.Single(rig.Ended).Reason);
        if (status == "Active")
        {
            Assert.Equal(SessionTurnOutcomes.Failed, rig.Info.LastTurnOutcome);
            Assert.Equal(MemoryEndedProcess.Sentence, rig.Info.LastTurnError);
        }
        else
        {
            Assert.Equal(SessionTurnOutcomes.Completed, rig.Info.LastTurnOutcome);   // the finished turn stays as it was
            Assert.Null(rig.Info.LastTurnError);
        }
    }

    [Theory]
    [InlineData(1, "Error", "process_exited:1", "Codex app-server exited with code 1", "exited:1")]
    [InlineData(0, "Stopped", "process_exited", null, "stopped")]
    public void Codex_any_other_exit_is_what_it_was(int code, string status, string reason, string? jobError, string endedReason)
    {
        var rig = CodexSession("Active");
        rig.Process.ContainmentEnd = ContainmentEnd.Normal;

        CodexExit(rig, code);

        Assert.Equal(status, rig.Info.Status);
        Assert.Equal(reason, rig.Info.StopReason);
        Assert.Empty(rig.Store.Messages);
        Assert.DoesNotContain(rig.Live, e => e.Type == "error");
        Assert.Null(rig.Info.LastTurnOutcome);
        if (jobError is null) Assert.Empty(_jobs.Failures);
        else Assert.Equal(jobError, Assert.Single(_jobs.Failures).Message);
        Assert.Equal(endedReason, Assert.Single(rig.Ended).Reason);
    }

    [Fact]
    public void Codex_a_process_the_host_says_nothing_about_exits_as_before()
    {
        var rig = CodexSession("Active");   // ContainmentEnd stays null, as on Windows and without a scope

        CodexExit(rig, 1);

        Assert.Equal("Error", rig.Info.Status);
        Assert.Equal("process_exited:1", rig.Info.StopReason);
    }

    // ---- OpenCode -------------------------------------------------------------------------------

    private sealed class OpenCodeRig
    {
        public required OpenCodeSessionService Service { get; init; }
        public required OpenCodeSessionInfo Info { get; init; }
        public required MemoryEndedProcess Process { get; init; }
        public List<string> Ended { get; } = [];
        public List<OpenCodeStreamEvent> Live { get; } = [];
        public required List<string> Log { get; init; }
    }

    private OpenCodeRig OpenCodeSession()
    {
        var log = new List<string>();
        var service = new OpenCodeSessionService(new OpenCodeConfig(), _jobs, new OpenCodeStore(), (line, _) => { lock (log) log.Add(line); });
        var process = StartProcess();
        var info = new OpenCodeSessionInfo
        {
            Id = "oc-session", Status = "Active", ProjectName = "fixture", ProjectPath = ".", JobId = Guid.NewGuid(),
        };
        var managed = new OpenCodeSessionService.ManagedSession(info, process, new CancellationTokenSource());
        var sessions = typeof(OpenCodeSessionService).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, ["oc-session", managed]);
        var rig = new OpenCodeRig { Service = service, Info = info, Process = process, Log = log };
        service.StreamEvent += (_, e) => { lock (rig.Live) rig.Live.Add(e); };
        service.SessionEnded += (_, reason) => { lock (rig.Ended) rig.Ended.Add(reason); };
        return rig;
    }

    private static void OpenCodeExit(OpenCodeRig rig)
        => typeof(OpenCodeSessionService).GetMethod("OnProcessExited", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(rig.Service, ["oc-session"]);

    [Fact]
    public void OpenCode_a_memory_end_stops_the_session_as_memory_limit()
    {
        var rig = OpenCodeSession();
        rig.Process.EndedForMemory();

        OpenCodeExit(rig);

        Assert.Equal("Stopped", rig.Info.Status);
        Assert.Equal(SessionStopReasons.MemoryLimit, rig.Info.StopReason);
        Assert.NotNull(rig.Info.StoppedAt);
        Assert.Null(rig.Info.ProcessId);
        Assert.False(SessionStopReasons.IsAutoResumable(rig.Info.StopReason));
        Assert.Single(rig.Live, e => e.Type == "error" && e.Content == MemoryEndedProcess.Sentence);
        Assert.Equal(rig.Info.JobId, Assert.Single(_jobs.Failures).Id);
        Assert.Equal(MemoryEndedProcess.Sentence, _jobs.Failures[0].Message);
        Assert.Equal("error", Assert.Single(rig.Ended));
        Assert.Single(rig.Log, line => line.Contains("stopped for memory"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenCode_any_other_exit_is_what_it_was(bool hostAnswers)
    {
        var rig = OpenCodeSession();
        if (hostAnswers) rig.Process.ContainmentEnd = ContainmentEnd.Normal;

        OpenCodeExit(rig);

        Assert.Equal("Error", rig.Info.Status);
        Assert.Equal("process_exited", rig.Info.StopReason);
        Assert.Null(rig.Info.StoppedAt);
        Assert.DoesNotContain(rig.Live, e => e.Type == "error");
        Assert.Equal("OpenCode ACP process exited unexpectedly", Assert.Single(_jobs.Failures).Message);
        Assert.Equal("error", Assert.Single(rig.Ended));
        Assert.Single(rig.Log, line => line.Contains("exited unexpectedly"));
        Assert.DoesNotContain(rig.Log, line => line.Contains("stopped for memory"));
    }

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
    }

    private sealed class RecordingJobs : IJobTracker
    {
        public List<(Guid Id, string Message)> Failures { get; } = [];
        public JobRecord CreateJob(JobSubmission submission) => new()
            { CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName };
        public void MarkRunning(Guid jobId) { }
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) { }
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null)
        { lock (Failures) Failures.Add((jobId, errorMessage)); }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }

    private sealed class CodexStore : ICodexSessionStore
    {
        private readonly List<CodexMessageRecord> _messages = [];
        public List<CodexMessageRecord> Messages { get { lock (_messages) return [.. _messages]; } }
        public List<CodexSessionRecord> GetActiveSessions() => [];
        public List<CodexSessionRecord> GetSessionsWithStopReason(string status, string stopReason) => [];
        public void SaveSession(CodexSessionRecord record) { }
        public CodexSessionRecord? FindSession(string sessionId) => null;
        public CodexSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<CodexSessionRecord> GetSessionsWithoutJobs() => [];
        public List<CodexSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public void DismissSession(string sessionId) { }
        public void AddMessage(CodexMessageRecord message) { lock (_messages) _messages.Add(message); }
        public void AddMessages(List<CodexMessageRecord> messages) { lock (_messages) _messages.AddRange(messages); }
        public List<CodexMessageRecord> GetMessages(string sessionId, int limit = 50_000) => Messages;
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
    }

    private sealed class OpenCodeStore : IOpenCodeSessionStore
    {
        public void AddMessages(List<OpenCodeMessageRecord> messages) { }
        public void AddMessage(OpenCodeMessageRecord m) { }
        public List<OpenCodeMessageRecord> GetMessages(string sessionId, int limit = 50_000) => [];
        public OpenCodeSessionRecord? FindSession(string sessionId) => null;
        public OpenCodeSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<OpenCodeSessionRecord> GetActiveSessions() => [];
        public List<OpenCodeSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public void SaveSession(OpenCodeSessionRecord record) { }
        public void DismissSession(string sessionId) { }
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
    }
}
