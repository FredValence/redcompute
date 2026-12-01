using System.Text;
using RedCompute.Core.Hardware;

using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.PluginSdk.Hosting;

/// <summary>
/// A path that belongs to one node; its rules are that node's (separator, case, qualification).
/// Crossing the host boundary as a <see cref="HostPath"/> says which machine a path is on.
/// </summary>
public readonly record struct HostPath(string NodeId, string Value)
{
    /// <summary>The bare path: display and logging are unchanged.</summary>
    public override string ToString() => Value;
}

/// <summary>
/// The machine a provider's work runs on: its processes, files, ports, platform and hardware.
/// Node zero's <see cref="Local.LocalExecutionHost"/> is today's code, moved behind this surface; a
/// remote node will implement the same surface over a link (later phases).
/// </summary>
public interface IExecutionHost
{
    /// <summary>The node this host executes on.</summary>
    string NodeId { get; }

    /// <summary>Binds a string to this host. No normalisation.</summary>
    HostPath Path(string value);

    IHostPathRules PathRules { get; }
    IHostProcesses Processes { get; }
    IHostContainment Containment { get; }
    IHostFileSystem Files { get; }
    IHostNetwork Network { get; }
    IHostPlatform Platform { get; }
    IHostHardware Hardware { get; }
    IHostQueries Queries { get; }

    /// <summary>The runtimes (ComfyUI, speech servers) this host serves (Phase 4, design 2.4).</summary>
    IHostRuntimes Runtimes { get; }
}

public interface IHostPathRules
{
    char DirectorySeparator { get; }

    /// <summary>The host's usual path comparison. Locally each site keeps the comparison it uses today.</summary>
    StringComparison Comparison { get; }

    bool IsPathFullyQualified(string path);
    string GetFullPath(string path);
    string Combine(params string[] parts);
}

// ---- processes ----------------------------------------------------------------------------------

/// <summary>How a launched process tree is tied to RedCompute.</summary>
public enum ContainmentMode
{
    /// <summary>Uncontained, as today's backend launches (ComfyUI, LocalWsl, Kev, git, docker, npm, the Claude fork probe).</summary>
    None,

    /// <summary>A session tree (locally <c>SessionProcessContainment.Start</c>): kill-on-close job, parentage escapee tracking, ledger.</summary>
    Session,

    /// <summary>A job without kill-on-close, ledgered (long-lived). Reached through <see cref="IHostContainment.Keep"/>.</summary>
    Kept,

    /// <summary>Suspended, desktop-shell parent, user environment block, then kept. Reached through <see cref="IHostContainment.StartDetachedKept"/>.</summary>
    DetachedDesktop,
}

/// <summary>The environment a launch starts from, before its overlay.</summary>
public enum EnvironmentBase
{
    /// <summary>RedCompute's own environment (every Phase 1 <see cref="IHostProcesses.Start"/> site).</summary>
    Inherit,

    /// <summary>The interactive user's environment block (desktop-parented launches only).</summary>
    UserProfile,

    /// <summary>Nothing but the overlay.</summary>
    Empty,
}

/// <summary>Exactly the two states every launch site uses today.</summary>
public enum StdioMode { NotRedirected, Pipe }

/// <summary>
/// What to launch, independent of the machine. The local host turns it into the same
/// <see cref="System.Diagnostics.ProcessStartInfo"/> the site built before, field for field.
/// </summary>
public sealed record HostSpawnSpec
{
    public required string FileName { get; init; }

    /// <summary>Arguments quoted by the OS rules. At most one of this and <see cref="RawArguments"/>.</summary>
    public IReadOnlyList<string>? ArgumentList { get; init; }

    /// <summary>A command tail passed verbatim, for sites that build their own quoting.</summary>
    public string? RawArguments { get; init; }

    /// <summary>Null inherits RedCompute's working directory, as an unset start info does.</summary>
    public HostPath? WorkingDirectory { get; init; }

    /// <summary>
    /// Variables set over the base, in order. Null or empty leaves the environment untouched; any
    /// entry makes the launch pass an explicit environment block, as setting
    /// <c>ProcessStartInfo.Environment[key]</c> does. A site that sets variables in a loop over a
    /// possibly empty dictionary is therefore reproduced exactly.
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvironmentOverlay { get; init; }

    /// <summary>Local lifetime metadata for scratch passed through an argument instead of the environment.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ScratchDirectory { get; init; }

    public EnvironmentBase EnvironmentBase { get; init; } = EnvironmentBase.Inherit;
    public StdioMode StandardInput { get; init; }
    public StdioMode StandardOutput { get; init; }
    public StdioMode StandardError { get; init; }

    /// <summary>Copied verbatim (for example <c>new UTF8Encoding(false)</c>); null keeps the default.</summary>
    public Encoding? StandardInputEncoding { get; init; }
    public Encoding? StandardOutputEncoding { get; init; }
    public Encoding? StandardErrorEncoding { get; init; }
    public bool CreateNoWindow { get; init; }

    /// <summary>False at every provider site.</summary>
    public bool UseShellExecute { get; init; }

    public required ContainmentMode Containment { get; init; }

    /// <summary>Who owns the tree: "claude-code", "codex", "comfyui", ... Names a session tree and its ledger.</summary>
    public required string OwnerLabel { get; init; }
}

/// <summary>
/// A launched process, shaped like the <see cref="System.Diagnostics.Process"/> members providers
/// use. The local implementation forwards each member and returns the process's own stream objects.
/// </summary>
public interface IHostProcess : IDisposable
{
    string NodeId { get; }
    int Id { get; }

    /// <summary><c>Process.StartTime</c> in UTC.</summary>
    DateTime StartTimeUtc { get; }

    /// <summary>Creation time as UTC ticks, the identity containment and the long-lived registry share.</summary>
    long CreatedUtcTicks { get; }

    /// <summary>Throws as <c>Process.StandardInput</c> does when stdin is not piped.</summary>
    StreamWriter StandardInput { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }

    void BeginOutputReadLine();
    void BeginErrorReadLine();

    /// <summary>One line of stdout; null at end of stream (as <c>DataReceivedEventArgs.Data</c>).</summary>
    event Action<string?>? OutputLine;

    /// <summary>One line of stderr; null at end of stream.</summary>
    event Action<string?>? ErrorLine;

    bool EnableRaisingEvents { get; set; }
    event EventHandler? Exited;
    bool HasExited { get; }
    int ExitCode { get; }
    void Kill(bool entireProcessTree);

    /// <summary>
    /// Why the process ended when the OS says more than the exit code (a Linux session killed for exceeding its
    /// memory ceiling): known before <see cref="Exited"/> is raised. Null while it runs or when nothing more is known.
    /// </summary>
    ContainmentEnd? ContainmentEnd => null;

    bool WaitForExit(int milliseconds);
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
}

/// <summary>A process seen on the host. <see cref="CreatedUtcTicks"/> is 0 when the OS would not say.</summary>
public sealed record HostProcessInfo(int Pid, int ParentPid, string Name, string? ExecutablePath, long CreatedUtcTicks);

public interface IHostProcesses
{
    /// <summary>
    /// Synchronous like <c>Process.Start</c>; null when the OS returns no process. Containment failing
    /// never fails the launch. Never starts readers and never awaits.
    /// </summary>
    IHostProcess? Start(HostSpawnSpec spec);

    /// <summary>
    /// Kill a PID recorded by an earlier run, only while it still looks like the CLI
    /// (locally <c>OwnedProcessKiller.TryKill</c>): the CLI's own name, or node, cmd or docker.
    /// </summary>
    bool TryKillRecorded(int? pid, string cliName, Action<string>? log = null);

    /// <summary>Kill a tree only while PID and creation time both match, sparing registered long-lived processes.</summary>
    bool KillIdentity(int pid, long createdUtcTicks, string owner);

    IReadOnlyList<HostProcessInfo> List();

    /// <summary>
    /// <see cref="List()"/>, with <see cref="HostProcessInfo.ExecutablePath"/> read for each process
    /// when <paramref name="executablePaths"/> (null where the OS will not say).
    /// </summary>
    IReadOnlyList<HostProcessInfo> List(bool executablePaths);

    HostProcessInfo? Find(int pid);
}

// ---- containment ---------------------------------------------------------------------------------

/// <summary>A contained process tree (locally <c>ContainedProcessTree</c>).</summary>
public interface IContainedTree
{
    string Owner { get; }
    int RootPid { get; }
    long RootCreatedUtcTicks { get; }
    bool IsReaped { get; }
    bool IsKept { get; }
    DateTimeOffset? LastExitAt { get; }
    IReadOnlyList<(int Pid, long CreatedUtcTicks)> LiveProcesses { get; }
    IReadOnlyList<(int Pid, long CreatedUtcTicks)> Escapees { get; }
    IReadOnlyList<(int Pid, long CreatedUtcTicks)> Refresh();
    bool Tracks(int pid, long createdUtcTicks);
    void Reap();
    /// <summary>Reap this session's job and confirm the job and tracked descendants have exited.</summary>
    Task<bool> TryReapAndConfirmExitAsync(CancellationToken ct) => Task.FromResult(false);
    void Release(bool deleteLedger);
    event Action<IContainedTree>? Reaped;
}

/// <summary>A desktop-parented launch: one cmd.exe line, the user's environment plus an overlay.</summary>
public sealed record DetachedSpawnSpec(string CommandLine, HostPath WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment, string Owner, string LedgerPath);

/// <summary>
/// A started desktop-parented launch, already kept and running.
/// <paramref name="Via"/> says how it left RedCompute's jobs: "desktop" (parented to the desktop
/// shell) or "breakaway".
/// </summary>
public sealed record DetachedLaunch(int Pid, long CreatedUtcTicks, IContainedTree Tree, string Via);

public interface IHostContainment
{
    Action<string>? Log { get; set; }

    /// <summary>The long-lived registry's guard: true for (pid, creation ticks) a reap must leave alone.</summary>
    Func<int, long, bool>? IsProtected { get; set; }

    string LedgerDirectory { get; }

    /// <summary>
    /// Boot: reap what an earlier run's sessions left behind, never this run's ledgers (on Linux, the session
    /// scopes, which outlive RedCompute).
    /// </summary>
    int SweepLedgers();

    /// <summary>
    /// Linux: sets the limits sessions run under and detects, once, whether the host can give each session its own
    /// cgroup (logging what is missing). The first call wins. Elsewhere it reports nothing to apply.
    /// </summary>
    SessionIsolationReport ConfigureSessionLimits(RedCompute.Core.Configuration.SessionLimitsConfig? config)
        => new("unsupported", [], null, null, 0, null);

    /// <summary>What session isolation is in force on this host, for its host facts. Null when it is not reported.</summary>
    SessionIsolationReport? SessionIsolation => null;

    bool IsSessionMember(int pid);
    IContainedTree? FindByRoot(int rootPid);
    IContainedTree? Keep(int rootPid, string owner, string ledgerPath);

    /// <summary>
    /// <see cref="Keep(int, string, string)"/>, only while the PID still has this creation time: the
    /// process a caller identified, never one that reused its PID since. Null otherwise.
    /// </summary>
    IContainedTree? Keep(int rootPid, long createdUtcTicks, string owner, string ledgerPath);

    IContainedTree? Resume(string owner, string ledgerPath);
    IContainedTree? Resume(string owner, string ledgerPath, IEnumerable<(int Pid, long CreatedUtcTicks)> identities);

    /// <summary>
    /// Start suspended under the desktop shell, keep, then resume: the 4f3ce47 sequence as one
    /// primitive, so nothing the process starts is ever outside its kept tree. Throws, with the reason
    /// as its message, when it cannot start or be kept; a process that was created is killed first.
    /// </summary>
    DetachedLaunch StartDetachedKept(DetachedSpawnSpec spec);
}

// ---- files ---------------------------------------------------------------------------------------

/// <summary><see cref="Attributes"/> carries <see cref="FileAttributes.ReparsePoint"/>.</summary>
public sealed record HostFileStat(bool Exists, bool IsDirectory, long Length, FileAttributes Attributes,
    DateTime LastWriteTimeUtc);

/// <summary>
/// The System.IO calls sites make today, with the same encodings, exceptions and enumeration
/// options. Synchronous members exist because several sites run in constructors at boot.
/// </summary>
public interface IHostFileSystem
{
    bool FileExists(HostPath path);
    bool DirectoryExists(HostPath path);
    HostFileStat Stat(HostPath path);

    /// <summary>The backing path of an existing local directory, with drive aliases resolved.</summary>
    string? GetFinalDirectoryPath(HostPath path) => null;
    string ReadAllText(HostPath path);
    Task<string> ReadAllTextAsync(HostPath path, CancellationToken ct = default);
    IEnumerable<string> ReadLines(HostPath path);
    byte[] ReadAllBytes(HostPath path);
    Stream OpenRead(HostPath path);

    /// <summary>
    /// Opens for reading while others keep the file open under <paramref name="share"/> (for example a
    /// CLI still appending to its transcript: <c>FileShare.ReadWrite | FileShare.Delete</c>).
    /// <see cref="OpenRead(HostPath)"/> is this with <see cref="FileShare.Read"/>.
    /// </summary>
    Stream OpenRead(HostPath path, FileShare share);

    /// <summary>
    /// The full path a link at <paramref name="path"/> points to (its final target when
    /// <paramref name="returnFinalTarget"/>), or null when it is not a link: <c>FileInfo.ResolveLinkTarget</c>,
    /// with its exceptions.
    /// </summary>
    string? ResolveLinkTarget(HostPath path, bool returnFinalTarget);

    /// <summary><c>File.GetAttributes</c>: a file's or a directory's attributes, throwing when neither exists.</summary>
    FileAttributes GetAttributes(HostPath path);
    void WriteAllText(HostPath path, string contents, Encoding? encoding = null);
    Task WriteAllTextAsync(HostPath path, string contents, Encoding? encoding = null, CancellationToken ct = default);
    void WriteAllBytes(HostPath path, byte[] bytes);

    /// <summary>
    /// Replaces <paramref name="path"/> durably: a temporary sibling reaches the disk before it is moved over the file, so a
    /// power cut leaves the old contents or the new ones, never a zero-filled file.
    /// </summary>
    void ReplaceAtomically(HostPath path, string contents);

    /// <summary>
    /// Moves a file that does not read out of the way (<c>&lt;name&gt;.unreadable-&lt;UTC time&gt;</c> beside it) before
    /// anything saves over it, and returns where it went; null when there was no file. Throws when it cannot be moved.
    /// </summary>
    HostPath? SetAside(HostPath path, DateTimeOffset now)
        => throw new NotSupportedException("This host cannot set a file aside.");

    void CreateDirectory(HostPath path);
    IEnumerable<HostPath> EnumerateFiles(HostPath directory, string pattern, SearchOption option);
    IEnumerable<HostPath> EnumerateDirectories(HostPath directory, string pattern, SearchOption option);
    void DeleteFile(HostPath path);
    void DeleteDirectory(HostPath path, bool recursive);

    /// <summary>A new empty directory under <see cref="TempPath"/>, named as the SDK's <c>IsolatedWorkingDirectory</c> names them.</summary>
    HostPath CreateTempDirectory(string prefix);

    HostPath TempPath { get; }
}

// ---- network -------------------------------------------------------------------------------------

/// <summary>A server-side endpoint reachable from the host. Disposing it ends the forward.</summary>
public interface IHostPortForward : IAsyncDisposable
{
    Uri ServerSideUri { get; }
}

public interface IHostNetwork
{
    /// <summary>True when a TCP listener on the host holds <paramref name="port"/>.</summary>
    bool IsListening(int port);

    /// <summary>How the server reaches a service the host serves at <paramref name="hostLocalUri"/>. Locally the same Uri.</summary>
    Uri ResolveServiceUri(Uri hostLocalUri);

    /// <summary>Makes a server-local endpoint reachable from the host. Locally the same Uri.</summary>
    Task<IHostPortForward> ReverseForwardAsync(Uri serverLocalUri, CancellationToken ct = default);

    /// <summary>
    /// The handler for the server's HTTP to a service the host serves at <paramref name="hostLocalUri"/>
    /// (Phase 4, design 2.2). Requests name the URL <see cref="ResolveServiceUri"/> gave. Locally a new
    /// default <see cref="System.Net.Http.HttpClientHandler"/>, exactly the handler <c>new HttpClient()</c>
    /// builds for itself; a remote host carries each request over the node link. The caller owns it
    /// (an <c>HttpClient</c> built on it disposes it by default).
    /// </summary>
    System.Net.Http.HttpMessageHandler CreateServiceHandler(Uri hostLocalUri);

    /// <summary>
    /// The handler for a status or health probe of that service. Locally <see cref="LoopbackProbe"/>: a
    /// connect to a loopback address gives up after a quarter second, so a stopped service is seen as
    /// stopped at once. Elsewhere the same as <see cref="CreateServiceHandler"/>.
    /// </summary>
    System.Net.Http.HttpMessageHandler CreateProbeHandler(Uri hostLocalUri) => CreateServiceHandler(hostLocalUri);

    /// <summary>
    /// A connected WebSocket to a service the host serves at <paramref name="hostLocalUri"/> (a
    /// <c>ws://</c> Uri as the host sees it). Locally a <see cref="System.Net.WebSockets.ClientWebSocket"/>
    /// with default options, connected to that Uri; a remote host carries its messages over the node
    /// link. The caller disposes it.
    /// </summary>
    Task<System.Net.WebSockets.WebSocket> ConnectWebSocketAsync(Uri hostLocalUri, CancellationToken ct = default);
}

// ---- platform ------------------------------------------------------------------------------------

public sealed record HostPlatformInfo(string Os, string OsDescription, string Architecture, string MachineName,
    string UserName)
{
    /// <summary>
    /// What kind of machine the firmware says this is (desktop, all-in-one, laptop, tablet, mini, server),
    /// or null when it does not say. A hint for the node's default icon, nothing more.
    /// </summary>
    public string? Chassis { get; init; }
}

public interface IHostPlatform
{
    HostPlatformInfo Info { get; }
    bool IsWindows { get; }
    bool IsLinux { get; }

    /// <summary><see cref="PlatformSupport.CanLaunchLocalBackends"/> for this host.</summary>
    bool CanLaunchLocalBackends { get; }

    string? GetEnvironmentVariable(string name);

    /// <summary>
    /// The OS folder itself. For RedCompute's own data use <see cref="ComputeDataRoot"/>; this is for
    /// locations RedCompute does not own (CLI homes and installs).
    /// </summary>
    string GetFolderPath(Environment.SpecialFolder folder);

    /// <summary>
    /// The root of RedCompute's persistent data on this host. Locally it is
    /// <see cref="RedCompute.Core.Storage.ComputeStorage.Current"/>'s data root.
    /// </summary>
    string ComputeDataRoot { get; }
}

// ---- hardware ------------------------------------------------------------------------------------

public interface IHostHardware
{
    /// <summary>
    /// Start sampling: the GPU library is initialised and the first CPU reading taken now, so the
    /// first <see cref="IHostHardwareSampler.Sample"/> already reports CPU usage since this call.
    /// </summary>
    IHostHardwareSampler OpenSampler();

    /// <summary>Combined capacity and free space across the host's local fixed filesystems.</summary>
    DiskCapacity? ReadDiskCapacity() => null;

    /// <summary>
    /// The process table VRAM attribution walks: each process's parent where the OS will say, then
    /// the processes to walk from.
    /// </summary>
    HostProcessParentage ProcessParentage();

    /// <summary>The CPU's marketing name, best effort: null when the OS does not say.</summary>
    string? ProcessorName();
}

/// <summary>An open hardware sampler. Disposing it releases the GPU library.</summary>
public interface IHostHardwareSampler : IDisposable
{
    /// <summary>True when GPUs are sampled (the GPU library loaded and found at least one).</summary>
    bool SamplesGpus { get; }

    /// <summary>
    /// One sample of CPU (usage since the previous sample), RAM, GPUs and per-process VRAM, stamped
    /// with when it was taken. <see cref="HardwareSnapshot.NodeId"/> and capability attribution
    /// (<see cref="GpuProcessInfo.CapabilitySlug"/>, <see cref="GpuInfo.CapabilityVram"/>) stay empty:
    /// RedCompute fills them.
    /// </summary>
    HardwareSnapshot Sample();
}

/// <param name="ChildToParent">A process's parent PID, for each process whose parent the OS reported.</param>
/// <param name="ProcessIds">The processes listed after the parents were read.</param>
public sealed record HostProcessParentage(IReadOnlyDictionary<int, int> ChildToParent, IReadOnlyList<int> ProcessIds);

// ---- host-side query -----------------------------------------------------------------------------

/// <summary>
/// How <see cref="IHostQueries.QuerySqliteReadOnly"/> opens the database, so each caller keeps the
/// connection it opened before the host: always <c>Mode=ReadOnly</c>, pooled or not, with or without
/// a busy timeout.
/// </summary>
public sealed record SqliteReadOptions
{
    /// <summary>Pooled, no busy timeout: <c>Data Source=...;Mode=ReadOnly</c>.</summary>
    public static SqliteReadOptions Default { get; } = new();

    /// <summary>False appends <c>;Pooling=False</c>: each query opens and closes the file.</summary>
    public bool Pooling { get; init; } = true;

    /// <summary><c>PRAGMA busy_timeout</c> run on the connection before the query; null runs none.</summary>
    public int? BusyTimeoutMilliseconds { get; init; }
}

public interface IHostQueries
{
    /// <summary>
    /// A read-only query against a live SQLite file on the host. Rows come back as data, so a remote
    /// host can serialise them; mapping stays with the caller. Each row maps column name to value as
    /// SQLite stored it (<see cref="long"/>, <see cref="double"/>, <see cref="string"/> or byte[]), NULL
    /// as null. Opening or running the query throws as the SQLite provider does.
    /// </summary>
    IReadOnlyList<IReadOnlyDictionary<string, object?>> QuerySqliteReadOnly(HostPath database, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null, SqliteReadOptions? options = null);
}
