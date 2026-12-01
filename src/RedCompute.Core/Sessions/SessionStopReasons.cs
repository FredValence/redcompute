namespace RedCompute.Core.Sessions;

public static class SessionStopReasons
{
    public const string UserStopped = "user_stopped";
    public const string MaintenanceRestart = "maintenance_restart";
    public const string OrphanedOnRestart = "orphaned_on_restart";
    public const string IdleTimeout = "idle_timeout";
    public const string NativeMcpPolicyChanged = "native_mcp_policy_changed";
    public const string LegacyIdleTtlExpired = "idle_ttl_expired";
    /// <summary>The session's working directory no longer exists (for example a removed git worktree). Never auto-resumed.</summary>
    public const string ProjectPathMissing = "project_path_missing";
    /// <summary>
    /// The harness ran above the session's access level and would not switch down, so it was
    /// stopped. The recorded level stands; the next launch applies it. Never auto-resumed.
    /// </summary>
    public const string AboveAccessLevel = "above_access_level";

    /// <summary>
    /// The session's cgroup reached its memory ceiling and the kernel killed it (Linux). The session
    /// is not auto-resumed: it would only hit the ceiling again. See <see cref="MemoryLimitMessage"/>.
    /// </summary>
    public const string MemoryLimit = "memory_limit";

    /// <summary>The sentence a person reads when a session was stopped for memory.</summary>
    public static string MemoryLimitMessage(long limitBytes)
    {
        const double gib = 1024.0 * 1024 * 1024;
        var size = limitBytes >= (long)gib
            ? $"{Math.Round(limitBytes / gib, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} GB"
            : $"{Math.Round(limitBytes / (1024.0 * 1024)).ToString("0", System.Globalization.CultureInfo.InvariantCulture)} MB";
        return $"This session used more memory than this server allows ({size}) and was stopped.";
    }

    public static bool IsRestartRecoverable(string? reason)
        => reason is MaintenanceRestart or OrphanedOnRestart;

    public static bool IsAutoResumable(string? reason)
        => IsRestartRecoverable(reason) || reason is IdleTimeout or LegacyIdleTtlExpired or NativeMcpPolicyChanged;
}
