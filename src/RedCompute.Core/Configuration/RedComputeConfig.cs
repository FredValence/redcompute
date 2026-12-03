using System.Text.Json.Serialization;

namespace RedCompute.Core.Configuration;

// Tunnel and autostart config are gone: RedCompute is a headless child of the Leaf
// kernel, which owns the one tunnel and the one autostart entry. Stale keys in an
// existing config.json are simply ignored on load.
public class RedComputeConfig
{
    public int ApiPort { get; set; } = 18800;
    public RemoteSessionRuntimeConfig? RemoteSessionRuntime { get; set; }
    public string LogLevel { get; set; } = "Info";
    public double ElectricityRatePerKwh { get; set; } = 0.15;
    /// <summary>Eagerly bring Docker Desktop up at launch. Off by default: Docker is only
    /// needed for sessions that ask for a container, and those start the daemon on demand.
    /// Turn this on to pay the daemon's startup cost at boot instead of on first use.</summary>
    public bool AutoStartDocker { get; set; } = false;
    public string CodeRedUrl { get; set; } = "http://127.0.0.1:18801";
    public string RedLeafUrl { get; set; } = "http://127.0.0.1:18804";
    public long InputAttachmentMaxFileSizeBytes { get; set; } = 25 * 1024 * 1024;
    public int InputAttachmentMaxCount { get; set; } = 10;
    public long InputAttachmentMaxTurnSizeBytes { get; set; } = 50 * 1024 * 1024;
    public int InputAttachmentTtlMinutes { get; set; } = 24 * 60;
    /// <summary>
    /// How long an eligible idle AI session may retain its provider process. Zero disables
    /// automatic parking. Eligibility is tracked by RedCompute and excludes queued input and
    /// live background work.
    /// </summary>
    public int AiSessionIdleTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// Linux only: the cgroup limits every agent session runs under (see <see cref="SessionLimitsConfig"/>).
    /// Absent from config.json means the defaults, computed from the machine.
    /// </summary>
    public SessionLimitsConfig SessionLimits { get; set; } = new();

    /// <summary>
    /// The S8 remote read pilot's lab gate (<see cref="NodeAssetReadPilotConfig"/>): null by default, which keeps
    /// <c>POST /nodes/internal/asset-read</c> refusing and <c>asset.read.v1</c> unlisted.
    /// </summary>
    public NodeAssetReadPilotConfig? NodeAssetReadPilot { get; set; }

    public Dictionary<string, CapabilityConfig> Capabilities { get; set; } = new();
}

/// <summary>
/// The resources agent sessions may use on a Linux server where RedCompute runs under a systemd user
/// manager with cgroup v2. Every session root starts in its own transient scope under one slice
/// (<c>app-redleaf_sessions.slice</c> beside the suite); these values are that scope's and that slice's limits. A member left
/// out takes the default computed from the machine's RAM; 0 means no limit. Ignored on Windows, where
/// a job object contains the tree without limits.
/// </summary>
public class SessionLimitsConfig
{
    /// <summary>False starts sessions without a scope of their own (and so without limits or tree containment).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per session, MiB, <c>MemoryMax</c>: the session is killed inside its own cgroup above it. Default: half the RAM, never under 1 GiB.</summary>
    public long? SessionMemoryMaxMb { get; set; }

    /// <summary>
    /// Per session, MiB, <c>MemoryHigh</c>: the session is throttled above it, and stopped if it stays there
    /// (<see cref="SessionMemoryHighGraceSeconds"/>). Default: off (0). Without it a process that outgrows
    /// <see cref="SessionMemoryMaxMb"/> is killed by the kernel in seconds and the session lives on.
    /// </summary>
    public long? SessionMemoryHighMb { get; set; }

    /// <summary>
    /// Seconds a session's unreclaimable (anonymous) memory may stay at or above <c>MemoryHigh</c> before RedCompute
    /// stops it for memory. Without swap the kernel can only throttle such a session, never kill it, so it would crawl
    /// just under its ceiling for good. Applies only where a <see cref="SessionMemoryHighMb"/> is set. Default 30; 0 only slows it.
    /// </summary>
    public int? SessionMemoryHighGraceSeconds { get; set; }

    /// <summary>All sessions together, MiB, the slice's <c>MemoryMax</c>. Default: RAM minus 2 GiB, never under 1 GiB.</summary>
    public long? TotalMemoryMaxMb { get; set; }

    /// <summary>The sessions' slice <c>CPUWeight</c> against the suite's default 100 (1-10000). Default 20. Only matters under contention.</summary>
    public int? CpuWeight { get; set; }

    /// <summary>Added to the OOM score of every session process (-1000..1000), so the global OOM killer prefers them. Default 500. Works without systemd.</summary>
    public int? OomScoreAdjust { get; set; }

    /// <summary>
    /// Added to the root's OOM score for every other process in a session's cgroup (capped at 1000), so that when the
    /// session reaches its memory ceiling the kernel kills what a tool started, not the agent CLI that holds the
    /// conversation. The kernel scales the difference by the ceiling: 400 is 40 % of it. Default 400; 0 turns it off.
    /// </summary>
    public int? OomDescendantOffset { get; set; }
}

public class CapabilityConfig
{
    public string? DisplayName { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public string? ActiveProvider { get; set; }
    /// <summary>
    /// The node new work of this capability runs on when a request names none and its placement does not
    /// decide it (placement routing, step three): a node id from <c>GET /nodes</c>, or null for node zero.
    /// </summary>
    public string? DefaultNodeId { get; set; }
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new();
}

public class ProviderConfig
{
    public required string Type { get; set; }

    // Entity-backed runtime identity. These values let a provider plugin remain
    // independent from the harness it wraps and distinguish dedicated instances
    // from shared backend profiles such as Ollama and Muse Spark over OpenCode.
    public string? EntityId { get; set; }
    public string? EntitySlug { get; set; }
    public string? DisplayName { get; set; }
    public string? Backend { get; set; }
    public string RuntimeBinding { get; set; } = "shared";

    // Local provider settings
    public string? WslDistro { get; set; }
    public string? VenvPath { get; set; }
    public string? ServerPath { get; set; }
    public int? BackendPort { get; set; }
    public string? Model { get; set; }
    public string? VoicesBasePath { get; set; }
    public string? HealthEndpoint { get; set; }
    public int StartupTimeoutSeconds { get; set; } = 180;
    // Structured local inference provider settings
    public string? Endpoint { get; set; }
    public string? ModelRevision { get; set; }
    public string? CalibrationRevision { get; set; }
    public int? TimeoutSeconds { get; set; }
    /// <summary>
    /// Optional explicit launch command. Null means RedCompute only attaches to the
    /// configured endpoint and never provisions or downloads anything.
    /// </summary>
    public string? LaunchCommand { get; set; }


    // RunPod settings
    public string? ApiKey { get; set; }

    /// <summary>
    /// The vaulted key together with the origin RedLeaf bound it to. Runtime only: it is
    /// replaced as one reference, never persisted, and is the only key plugins may send
    /// (see RedCompute.PluginSdk.ProviderKeyBindings).
    /// </summary>
    [JsonIgnore]
    public ProviderKeyBinding? KeyBinding { get; set; }
    public string? PodId { get; set; }
    public int GpuCount { get; set; } = 1;
    public bool AutoStopOnExit { get; set; } = true;

    // Additional per-capability settings stored as key-value
    [JsonExtensionData]
    public Dictionary<string, object?>? Extra { get; set; }
}

/// <summary>A provider API key and the normalised scheme://host:port it may be sent to.</summary>
public sealed record ProviderKeyBinding(string ApiKey, string Destination);
