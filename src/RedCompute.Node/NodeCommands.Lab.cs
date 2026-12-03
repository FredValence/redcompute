using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    /// <summary>The flag that is the owner's explicit, machine-side opt-in to the S8 lab pilot.</summary>
    public const string LabOptInFlag = "lab-opt-in";

    /// <summary>
    /// <c>leaf-node lab asset-fixture …</c> (S8 R1, lab pilot only): the owner, on this machine, enrolls the one PNG the
    /// paired server may read (and opts in with <c>--lab-opt-in</c>), shows, disables, enables or removes it. Nothing on
    /// the link can do any of this. The running agent is told at once: reads in flight end, and its next hello lists
    /// <c>asset.read.v1</c> exactly while a read is possible.
    /// </summary>
    private async Task<int> LabAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 2 || args[0] != "asset-fixture") throw new NodeCommandException("usage", Usage, NodeExitCodes.Usage);
        var sub = args[1];
        var positional = args.Length > 2 && !args[2].StartsWith("--", StringComparison.Ordinal) ? args[2] : null;
        var options = ParseOptions(args.Skip(positional is null ? 2 : 3).ToArray());
        var pairing = env.StateStore.Load().Pairing
                      ?? throw new NodeCommandException("not_paired", "This node is not paired: the fixture belongs to a pairing.", NodeExitCodes.Refused);
        var store = new AssetFixtureStore(env.Paths, env.Time);
        switch (sub)
        {
            case "add":
            {
                RequireOptIn(options);
                var file = positional ?? throw new NodeCommandException("usage", "Which PNG? leaf-node lab asset-fixture add <file.png> --asset-id <id>.png --lab-opt-in",
                    NodeExitCodes.Usage);
                var fixture = store.Add(pairing.NodeId, file, Require(options, "asset-id"));
                env.Audit.Record("local", "asset-fixture-add", fixture.AssetId,
                    $"size {fixture.Size} sha256 {fixture.Sha256} generation {fixture.Generation}");
                output.WriteLine($"Enrolled {fixture.AssetId} for {pairing.NodeId}: {fixture.Size} bytes, SHA-256 {fixture.Sha256}, "
                    + $"last write {fixture.LastWriteUtc:O}, generation {fixture.Generation}.");
                output.WriteLine("Lab opt-in is on: the paired server may read this one file, with a grant its controller key signs per read.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "status":
            {
                var state = store.Load(pairing.NodeId);
                output.WriteLine($"Lab asset reads for {pairing.NodeId}: opt-in {(state.OptIn ? "on" : "off")}, "
                    + (state.Fixture is { } f
                        ? $"fixture {f.AssetId} ({f.Size} bytes, SHA-256 {f.Sha256}, last write {f.LastWriteUtc:O}, generation {f.Generation})."
                        : "no fixture."));
                var leafRecorded = pairing.ServerInstallId is { Length: > 0 };
                if (!leafRecorded)
                    output.WriteLine("This pairing recorded no Leaf install id, so the node refuses every read "
                        + $"({AssetReadErrors.GrantMismatch}), fixture or not: the Leaf it paired with did not send one. "
                        + "Re-pinning does not change that; unpair and pair again with a Leaf that sends it.");
                output.WriteLine(state.Readable && leafRecorded ? "The server may read it." : "The server cannot read anything.");
                return NodeExitCodes.Ok;
            }
            case "remove":
            {
                var removed = store.Remove(pairing.NodeId);
                if (removed is null)
                {
                    output.WriteLine("No fixture is enrolled.");
                    return NodeExitCodes.Ok;
                }
                await NotifyAssetsAsync(ct);
                var deleted = store.DeleteFile(pairing.NodeId, removed.AssetId);
                for (var attempt = 0; !deleted && attempt < 20; attempt++)
                {
                    await Task.Delay(100, ct);
                    deleted = store.DeleteFile(pairing.NodeId, removed.AssetId);
                }
                env.Audit.Record("local", "asset-fixture-remove", removed.AssetId, $"generation {removed.Generation} file {(deleted ? "deleted" : "kept")}");
                output.WriteLine(deleted
                    ? $"Removed {removed.AssetId}: the server can no longer read it, and its copy here is deleted."
                    : $"Removed {removed.AssetId}: the server can no longer read it, but its copy here could not be deleted yet.");
                return deleted ? NodeExitCodes.Ok : NodeExitCodes.Failed;
            }
            case "disable" or "enable":
            {
                var on = sub == "enable";
                if (on) RequireOptIn(options);
                var state = store.SetOptIn(pairing.NodeId, on);
                env.Audit.Record("local", "asset-fixture-" + sub, state.Fixture?.AssetId ?? "-", null);
                output.WriteLine(on
                    ? state.Fixture is null ? "Lab opt-in is on; no fixture is enrolled." : $"Lab opt-in is on: the server may read {state.Fixture.AssetId}."
                    : "Lab opt-in is off: the server cannot read anything here. The fixture stays enrolled.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            default:
                throw new NodeCommandException("usage", $"Unknown asset-fixture command '{sub}'.\n\n{Usage}", NodeExitCodes.Usage);
        }
    }

    private static void RequireOptIn(IReadOnlyDictionary<string, string?> options)
    {
        if (!options.ContainsKey(LabOptInFlag))
            throw new NodeCommandException("opt_in_required",
                $"This lets the paired Leaf read a file from this machine (lab pilot). Opt in explicitly: add --{LabOptInFlag}.", NodeExitCodes.Refused);
    }

    private async Task NotifyAssetsAsync(CancellationToken ct)
    {
        if (await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "assets" }, ct: ct) is null)
            output.WriteLine("Leaf Node is not running: it reads the change when it starts.");
    }
}
