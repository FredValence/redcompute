namespace RedCompute.Core.Configuration;

/// <summary>
/// The S8 remote read pilot's lab gate (R2): the one enrolled pairing <c>POST /nodes/internal/asset-read</c> may read
/// from. Absent from <c>config.json</c> (the default), or with either member empty, the route refuses every request and
/// NodeHub does not list <c>asset.read.v1</c>, so no link negotiates it. Set only on the disposable lab host.
/// </summary>
public sealed class NodeAssetReadPilotConfig
{
    /// <summary>The enrolled pairing's node id (<c>node_</c> + ULID): pairing again mints a new one, which this no longer names.</summary>
    public string NodeId { get; set; } = "";

    /// <summary>
    /// This Leaf's install id exactly as that node recorded it at pairing (<c>serverInstallId</c> in its node.json):
    /// every grant is bound to it, and the node refuses a grant for another Leaf.
    /// </summary>
    public string LeafInstallId { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(NodeId) && !string.IsNullOrWhiteSpace(LeafInstallId);
}
