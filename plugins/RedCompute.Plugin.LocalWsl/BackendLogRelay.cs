using System.Text.Json;
using RedCompute.Core.Configuration;

namespace RedCompute.Plugin.LocalWsl;

/// <summary>
/// What of a local backend's own output (its stdout and stderr) reaches RedCompute's log, and with it its SQLite log and
/// the <c>compute-logs</c> stream. A backend's server logs what it is asked to do: the local TTS server logs an excerpt of
/// the text it speaks, so relaying every line would put that text in a log that outlives the call.
/// <para>
/// <c>backendLogRelay</c> in the provider's settings picks one of <c>all</c> (every line), <c>warnings</c> (only
/// lines that start with a WARNING, ERROR or CRITICAL level, reported as the level and the length, never the text) and
/// <c>none</c>. Without it, the voice capabilities (<c>stt</c>, <c>tts</c>) use <c>warnings</c> and every other provider
/// <c>all</c>, as before. Every line is relayed only while the backend is starting, because a backend that fails to
/// start is diagnosed from them and no request has been served yet. In every other state (running, draining, stopped,
/// failed) the filter applies: a backend whose stdout is buffered writes what it served when it exits, which is while
/// it is being stopped.
/// </para>
/// </summary>
internal static class BackendLogRelay
{
    internal const string SettingName = "backendLogRelay";
    internal const string All = "all";
    internal const string Warnings = "warnings";
    internal const string None = "none";

    private static readonly string[] Levels = ["WARNING", "WARN", "ERROR", "CRITICAL", "FATAL"];

    /// <summary>The mode for a provider: its setting when valid, else the default for its capability.</summary>
    internal static string ModeFor(ProviderConfig config, string capabilitySlug)
    {
        if (config.Extra is { } extra && extra.TryGetValue(SettingName, out var value))
        {
            var text = value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
                string plain => plain,
                _ => null,
            };
            if (text is not null)
            {
                text = text.Trim().ToLowerInvariant();
                if (text is All or Warnings or None) return text;
            }
        }
        return capabilitySlug is "stt" or "tts" ? Warnings : All;
    }

    /// <summary>The text to log for one backend line, or null to drop it.</summary>
    /// <param name="startingUp">True only while the backend is starting.</param>
    /// <param name="stream">The log prefix of the stream, for example <c>Backend</c> or <c>Backend:err</c>.</param>
    internal static string? Relay(string mode, bool startingUp, string stream, string line)
    {
        if (startingUp || mode == All) return $"[{stream}] {line}";
        if (mode == None) return null;
        var level = LevelOf(line);
        return level is null ? null : $"[{stream}] {level} line withheld ({line.Length} characters)";
    }

    /// <summary>
    /// The level named by one of the first three words of a line: "WARNING: ...", "[ERROR] ...",
    /// "2026-12-06 10:00:00,123 ERROR ...". Only the first three words are looked at.
    /// </summary>
    private static string? LevelOf(string line)
    {
        var rest = line.AsSpan();
        for (var word = 0; word < 3; word++)
        {
            rest = rest.TrimStart();
            if (rest.IsEmpty) break;
            var end = rest.IndexOf(' ');
            var token = (end < 0 ? rest : rest[..end]).Trim("[]:-");
            foreach (var level in Levels)
                if (token.Equals(level, StringComparison.OrdinalIgnoreCase))
                    return level == "WARN" ? "WARNING" : level;
            if (end < 0) break;
            rest = rest[end..];
        }
        return null;
    }
}
