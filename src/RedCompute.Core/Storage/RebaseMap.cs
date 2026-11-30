using System.Text.Json;

namespace RedCompute.Core.Storage;

/// <summary>One folder that moved: everything under <see cref="From"/> now lives under <see cref="To"/>.</summary>
public sealed record RebaseEntry(string From, string To);

/// <summary>The value of <c>REDCOMPUTE_REBASE_MAP</c> is not a rebase map RedCompute can use.</summary>
public sealed class RebaseMapException(string message) : InvalidOperationException(message);

/// <summary>
/// A move, as the Leaf kernel describes it: a generation number and an ordered list of absolute folder
/// pairs. Stored values under a <c>from</c> folder are rewritten under its <c>to</c> folder; values under
/// none of them are never touched (ComfyUI on another drive, models on F:, a backup folder elsewhere).
/// <code>{ "generation": 3, "map": [ { "from": "C:\\Users\\a\\AppData\\Local\\RedCompute", "to": "D:\\Leaf\\RedCompute" } ] }</code>
/// </summary>
public sealed class RebaseMap
{
    /// <summary>The environment variable the kernel sets while a rebase is pending.</summary>
    public const string Variable = "REDCOMPUTE_REBASE_MAP";

    public RebaseMap(long generation, IReadOnlyList<RebaseEntry> entries, string? sourcePlatform = null, string? moveId = null)
    {
        Generation = generation;
        Entries = entries;
        SourcePlatform = sourcePlatform;
        MoveId = moveId;
    }

    public long Generation { get; }
    public IReadOnlyList<RebaseEntry> Entries { get; }
    public string? SourcePlatform { get; }
    public string? MoveId { get; }

    /// <summary>
    /// The map of this process, or null when <see cref="Variable"/> is absent (nothing to do). Throws
    /// <see cref="RebaseMapException"/> for a value that is present but malformed.
    /// </summary>
    public static RebaseMap? FromEnvironment(Func<string, string?> getVariable)
    {
        var raw = getVariable(Variable);
        return raw is null ? null : Parse(raw);
    }

    /// <summary>Parses the JSON form; every failure is a <see cref="RebaseMapException"/> that names what is wrong.</summary>
    public static RebaseMap Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false });
        }
        catch (JsonException ex)
        {
            throw new RebaseMapException($"{Variable} is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new RebaseMapException($"{Variable} must be a JSON object with \"generation\" and \"map\".");

            JsonElement generationElement = default, mapElement = default;
            string? sourcePlatform = null, moveId = null;
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("generation") || property.Name.Equals("generation", StringComparison.OrdinalIgnoreCase))
                    generationElement = property.Value;
                else if (property.Name.Equals("map", StringComparison.OrdinalIgnoreCase))
                    mapElement = property.Value;
                else if (property.Name.Equals("sourcePlatform", StringComparison.OrdinalIgnoreCase))
                    sourcePlatform = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() : throw new RebaseMapException($"{Variable} has an invalid sourcePlatform.");
                else if (property.Name.Equals("moveId", StringComparison.OrdinalIgnoreCase))
                    moveId = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() : throw new RebaseMapException($"{Variable} has an invalid moveId.");
            }

            if (generationElement.ValueKind != JsonValueKind.Number || !generationElement.TryGetInt64(out var generation)
                || generation < 0)
                throw new RebaseMapException($"{Variable} needs a non-negative integer \"generation\".");
            if (mapElement.ValueKind != JsonValueKind.Array)
                throw new RebaseMapException($"{Variable} needs a \"map\" array of {{ \"from\", \"to\" }} pairs.");

            if ((sourcePlatform is null) != (moveId is null)
                || (sourcePlatform is not null && (sourcePlatform is not ("windows" or "linux")
                    || !Guid.TryParseExact(moveId, "N", out _))))
                throw new RebaseMapException($"{Variable} needs a supported sourcePlatform and moveId for an imported Leaf.");

            var entries = new List<RebaseEntry>();
            var index = 0;
            foreach (var item in mapElement.EnumerateArray())
            {
                var from = ReadFolder(item, "from", index, sourcePlatform);
                var to = ReadFolder(item, "to", index);
                entries.Add(new RebaseEntry(from, to));
                index++;
            }
            return new RebaseMap(generation, entries, sourcePlatform, moveId);
        }
    }

    private static string ReadFolder(JsonElement item, string name, int index, string? sourcePlatform = null)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new RebaseMapException($"{Variable} map[{index}] must be an object with \"from\" and \"to\".");
        foreach (var property in item.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            if (string.IsNullOrWhiteSpace(value) || !(sourcePlatform is null ? Path.IsPathFullyQualified(value) : ImportPath(value, sourcePlatform) is not null))
                throw new RebaseMapException(
                    $"{Variable} map[{index}].{name} must be an absolute folder path, but it is '{value}'.");
            return value;
        }
        throw new RebaseMapException($"{Variable} map[{index}] is missing \"{name}\".");
    }

    /// <summary>
    /// The value under its new folder, or null when no <c>from</c> folder contains it (or it is already
    /// under the matching <c>to</c>, which keeps a second run from rewriting its own output). The most
    /// specific (longest) <c>from</c> wins when folders nest.
    /// </summary>
    public string? Rebase(string? path)
    {
        if (string.IsNullOrEmpty(path) || !StoredPaths.IsAbsolute(path)) return null;
        if (SourcePlatform is not null) return RebaseImportedPath(path);
        RebaseEntry? best = null;
        var bestLength = -1;
        foreach (var entry in Entries)
        {
            if (!StoredPaths.IsUnder(entry.From, path)) continue;
            var length = StoredPaths.Normalize(entry.From).Length;
            if (length > bestLength) { best = entry; bestLength = length; }
        }
        if (best is null) return null;
        // Already moved (the new folder lies inside the old one, or the value was rebased before).
        if (StoredPaths.IsUnder(best.To, path)) return null;

        var tail = StoredPaths.RelativeTail(best.From, path)!;
        if (tail.Length == 0) return best.To;
        var separator = best.To.Contains('\\') ? '\\' : '/';
        var target = best.To.TrimEnd('\\', '/');
        return target + separator + tail.Replace('/', separator);
    }

    private string? RebaseImportedPath(string path)
    {
        var normalized = ImportPath(path, SourcePlatform!);
        if (normalized is null) return null;
        var comparison = SourcePlatform == "windows" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var best = Entries.Select(entry => (Entry: entry, Root: ImportPath(entry.From, SourcePlatform!)))
            .Where(pair => pair.Root is not null && (string.Equals(normalized, pair.Root, comparison)
                || normalized.StartsWith(pair.Root.TrimEnd('/') + "/", comparison)))
            .OrderByDescending(pair => pair.Root!.Length).FirstOrDefault();
        if (best.Root is null) return null;
        var target = best.Entry.To;
        // The receiving path may remain beneath a source root on a same-OS move.
        if (SourcePlatform == (OperatingSystem.IsWindows() ? "windows" : "linux")
            && StoredPaths.IsUnder(target, path)) return null;

        var tail = normalized[best.Root.Length..].TrimStart('/');
        if (tail.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part =>
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || (OperatingSystem.IsWindows() && !ValidWindowsSegment(part))))
            return null;
        return tail.Length == 0 ? target : Path.Combine(target, tail.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string? ImportPath(string path, string platform)
    {
        var windows = platform == "windows";
        var value = windows ? path.Replace('\\', '/') : path;
        var pieces = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Any(piece => piece is "." or ".." || piece.Contains('\0'))
            || (windows && pieces.Skip(value.StartsWith("//") ? 0 : 1).Any(piece => !ValidWindowsSegment(piece))))
            return null;
        if (!windows) return value.StartsWith('/') && !value.StartsWith("//") ? "/" + string.Join('/', pieces).TrimEnd('/') : null;
        if (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '/')
            return string.Join('/', pieces);
        return value.StartsWith("//", StringComparison.Ordinal) && pieces.Length >= 2 ? "//" + string.Join('/', pieces) : null;
    }

    private static bool ValidWindowsSegment(string name)
    {
        if (name.TrimEnd(' ', '.') != name || name.Any(ch => ch < 32 || "<>:\"/\\|?*".Contains(ch))) return false;
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return stem.Length != 4 || stem[..3] is not ("COM" or "LPT") || !"123456789¹²³".Contains(stem[3]);
    }

    /// <summary>True when <paramref name="path"/> is under any <c>from</c> folder.</summary>
    public bool IsUnderFrom(string? path)
        => !string.IsNullOrEmpty(path) && (SourcePlatform is not null ? RebaseImportedPath(path) is not null
            : Entries.Any(entry => StoredPaths.IsUnder(entry.From, path)));
}
