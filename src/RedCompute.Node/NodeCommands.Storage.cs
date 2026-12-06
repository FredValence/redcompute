using System.Globalization;
using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    /// <summary>
    /// <c>leaf-node storage enable [--quota 50GB] | disable | status</c> (S8 product surface): the owner, on this machine,
    /// allows the paired Leaf to keep its files in this pairing's private store, up to a quota, or stops it. Nothing on the
    /// link can do any of this. Turning it off refuses every read, write and delete at once and deletes nothing. The
    /// running agent is told at once: operations in flight end, and its next hello lists <c>asset.store.v1</c> exactly
    /// while the store is on.
    /// </summary>
    private async Task<int> StorageAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 1) throw new NodeCommandException("usage", Usage, NodeExitCodes.Usage);
        var sub = args[0];
        var options = ParseOptions(args.Skip(1).ToArray());
        var pairing = env.StateStore.Load().Pairing
                      ?? throw new NodeCommandException("not_paired", "This node is not paired: the store belongs to a pairing.", NodeExitCodes.Refused);
        var store = new AssetStore(env.Paths, env.Time);
        switch (sub)
        {
            case "enable":
            {
                var quota = options.TryGetValue("quota", out var text) ? ParseSize(text) : (long?)null;
                var state = store.Enable(pairing.NodeId, quota);
                env.Audit.Record("local", "asset-store-enable", "done", $"quota {state.QuotaBytes}");
                output.WriteLine($"This Leaf may keep its files here, up to {Size(state.QuotaBytes)} "
                    + $"({Size(state.UsedBytes)} in {state.Assets.Count} file(s) now). Turn it off with: leaf-node storage disable");
                if (pairing.ServerInstallId is not { Length: > 0 })
                    output.WriteLine("This pairing recorded no Leaf install id, so the node refuses every file operation "
                        + $"({AssetErrors.GrantMismatch}): unpair and pair again with a Leaf that sends it.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "disable":
            {
                var state = store.Disable(pairing.NodeId);
                env.Audit.Record("local", "asset-store-disable", "done", $"{state.Assets.Count} file(s) kept");
                output.WriteLine($"Turned off: the Leaf can no longer read, write or delete files here. The {state.Assets.Count} "
                    + "file(s) it kept stay on this machine until you turn it on again and the Leaf brings them home.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "status":
            {
                var state = store.Load(pairing.NodeId);
                var figures = store.Figures(pairing.NodeId);
                output.WriteLine($"Leaf files for {pairing.NodeId}: {(state.Enabled ? "on" : "off")}, quota {Size(state.QuotaBytes)}, "
                    + $"{state.Assets.Count} file(s), {Size(state.UsedBytes)} used, {Size(figures.FreeBytes)} free on this disk.");
                if (pairing.ServerInstallId is not { Length: > 0 })
                    output.WriteLine($"This pairing recorded no Leaf install id, so every file operation is refused ({AssetErrors.GrantMismatch}).");
                return NodeExitCodes.Ok;
            }
            default:
                throw new NodeCommandException("usage", $"Unknown storage command '{sub}'.\n\n{Usage}", NodeExitCodes.Usage);
        }
    }

    /// <summary>A size: bytes, or a number with KB, MB, GB or TB (powers of 1024).</summary>
    internal static long ParseSize(string? text)
    {
        var value = (text ?? "").Trim().ToUpperInvariant();
        long unit = 1;
        foreach (var (suffix, factor) in new[] { ("TB", 1L << 40), ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10), ("B", 1L) })
        {
            if (!value.EndsWith(suffix, StringComparison.Ordinal)) continue;
            unit = factor;
            value = value[..^suffix.Length].Trim();
            break;
        }
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) || number <= 0
            || number * unit > long.MaxValue)
            throw new NodeCommandException("usage", $"'{text}' is not a size: give bytes, or a number with KB, MB, GB or TB.", NodeExitCodes.Usage);
        return (long)(number * unit);
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    private async Task NotifyAssetsAsync(CancellationToken ct)
    {
        if (await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "assets" }, ct: ct) is null)
            output.WriteLine("Leaf Node is not running: it reads the change when it starts.");
    }
}
