using RedBamboo.AppHost.Discovery;
using RedBamboo.AppHost.Logging;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Configuration;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

public class RedComputeServiceDescriptor : RegistryServiceDescriptor
{
    private readonly RedComputeConfig _config;
    private readonly CapabilityRegistry _registry;
    private readonly LogService? _logService;
    private readonly EndpointRegistry _endpointRegistry;

    public RedComputeServiceDescriptor(RedComputeConfig config, CapabilityRegistry registry, LogService? logService, EndpointRegistry endpointRegistry)
        : base(endpointRegistry)
    {
        _config = config;
        _registry = registry;
        _logService = logService;
        _endpointRegistry = endpointRegistry;
    }

    /// <summary>Single source of truth for the app version (also sent as X-RedCompute-Version).</summary>
    public const string AppVersion = "0.2.0";

    public const string ServiceDisplayName = "RedCompute";

    public override string ServiceName => ServiceDisplayName;
    public override string Version => AppVersion;
    public override string Description => "AI-native inference abstraction layer — TTS, STT, image gen, music gen, AI sessions";
    public override string ApiBase => $"http://127.0.0.1:{_config.ApiPort}";
    public override string? IconClass => "ph-fill ph-cpu";
    public override string? IconColor => "#5B8BC4";

    /// <summary>
    /// The capabilities /health, /discover and the discovery catalog list. Each status is the status poll's last
    /// reading (<see cref="ProviderStatusCache"/>): building this never asks a provider.
    /// </summary>
    public override Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync()
    {
        var caps = new List<CapabilityDescriptor>();
        foreach (var (slug, entry) in _registry.Capabilities.ToArray())
        {
            var status = _registry.CachedStatus(entry).ToString();

            var endpoints = BuildEndpoints(slug, entry);

            caps.Add(new CapabilityDescriptor(
                slug,
                entry.Definition.DisplayName,
                status,
                Description: entry.Definition.Description,
                Endpoints: endpoints.Count > 0 ? endpoints : null));
        }
        if (_logService is not null)
            caps.Add(LogEndpoints.GetLogCapabilityDescriptor(_logService));
        caps.Add(RedBamboo.AppHost.Telemetry.TelemetryEndpoints.GetTelemetryCapabilityDescriptor());
        return Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(caps);
    }

    /// <summary>
    /// The <c>nodes</c> area: the computers RedCompute runs work on. Its routes are read from the
    /// route table under <c>/nodes</c>; the concept tells an Agent what a node is.
    /// </summary>
    public override Task<IReadOnlyList<DiscoveryArea>> GetAreasAsync()
        => Task.FromResult<IReadOnlyList<DiscoveryArea>>([NodesArea]);

    internal static readonly DiscoveryArea NodesArea = new(
        Id: "nodes",
        Name: "Computers",
        Kind: "kernel",
        RoutePrefix: "/nodes",
        Summary: "The computers RedCompute runs work on: node zero (this machine, kind local) and the machines paired with "
            + "Leaf that run Leaf Node (kind remote). Each node reports its platform, a hardware summary, its status, "
            + "and placement {eligible, reason}; node zero lists the capabilities and providers it runs, a remote node the "
            + "capabilities its runtimes serve (image-gen through ComfyUI). A remote node is eligible when it is confirmed, online "
            + "and its Leaf Node speaks runtime.v1 and forward.http.v1 (else needs_update, node_offline...). It is its owner's and "
            + "admins' (an Agent counts as its person): only they see it here and may name it in placement.nodeId on "
            + "/{slug}/generate or ?nodeId= on /control/start|stop/{slug}; for anyone else it is 404 node_not_found, as an "
            + "unknown id. Work runs on a remote node only when it is named (422 provider_unavailable_on_node with availableOn "
            + "when no provider there serves the capability, 503 provider_not_running with nodeId when its runtime is not "
            + "running; nothing starts by itself). Automatic placement always uses node zero. GET /status lists each capability's "
            + "providers on remote nodes in nodes[]. Pairing, confirming, renaming and revoking are "
            + "the kernel's /api/nodes routes. Use 'local' as the id of this machine. GET /nodes/agent says where the Nightly "
            + "published Leaf Node (archives, hashes, one install command per OS).",
        Concepts:
        [
            new DiscoveryConcept("node", "Computer",
                "A machine RedCompute runs work on. Node zero's id is generated once and kept in node.json; a remote node's id is "
                + "its kernel node entity's. Identity comes from the kernel, liveness from the node's link.",
                [
                    new DiscoveryField("id", "string", Required: true, Description: "Stable node id (node_<ulid>); 'local' is an alias for this machine"),
                    new DiscoveryField("name", "string", Required: true, Description: "Display name"),
                    new DiscoveryField("kind", "string", Required: true, Description: "local (this machine) or remote (a paired machine running leaf-node)"),
                    new DiscoveryField("status", "string", Required: true, Description: "online, offline, revoked, needs-update or pending-confirmation"),
                    new DiscoveryField("statusReason", "string", Description: "Why, e.g. heartbeat_timeout, revoked_by_owner, unpaired_by_node"),
                    new DiscoveryField("isLocal", "boolean", Required: true, Description: "True for the machine this RedCompute runs on"),
                    new DiscoveryField("owner", "string", Description: "The user id the remote node belongs to"),
                    new DiscoveryField("confirmed", "boolean", Description: "The owner confirmed 'This is my node'; unconfirmed nodes are never eligible"),
                    new DiscoveryField("placement", "object", Required: true, Description: "{eligible, reason}: whether work may be placed on the node"),
                    new DiscoveryField("link", "object", Description: "A remote node's live link: connectedAt, rttMs, protocol, features, agentVersion, updateAvailable"),
                    new DiscoveryField("clis", "array", Description: "CLIs a remote node found: name, installed, version, signedIn, authMethod"),
                    new DiscoveryField("capabilities", "array", Description: "Capabilities on this node, each with its providers and their status; on a remote node {slug, provider, status, available, reason, accelerator, runtime {id, label, version, managed}}"),
                ]),
            new DiscoveryConcept("feature", PlacementNodesFeature,
                "This RedCompute runs work on a remote node named in placement.nodeId (Phase 4): each capability has a provider "
                + "per node whose runtimes serve it, under node zero's provider name. Send a remote nodeId only to a RedCompute "
                + "that lists this feature; an older one cannot run work there."),
        ]);

    /// <summary>The feature callers check before they send a remote <c>placement.nodeId</c> (design 7, skew rules).</summary>
    public const string PlacementNodesFeature = "placement.nodes.v1";

    public override Task<object?> GetHealthExtrasAsync()
    {
        // /health's status (ok|degraded) comes from the poll's last readings; say how old they are.
        var statuses = _registry.ProviderStatuses;
        var statusAsOf = statuses.OldestReading(_registry.NodeZeroProviders());
        return Task.FromResult<object?>(new
        {
            capabilities = _registry.Capabilities.Count,
            statusAsOf,
            statusAgeSeconds = statuses.AgeSeconds(statusAsOf),
            statusPollSeconds = ProviderStatusCache.PollInterval.TotalSeconds,
        });
    }

    private List<EndpointDescriptor> BuildEndpoints(string slug, CapabilityEntry entry)
    {
        var endpoints = new List<EndpointDescriptor>();
        if (entry.IsExternal)
        {
            endpoints.Add(new EndpointDescriptor(
                "POST", "/jobs/external",
                $"Create or idempotently reuse a {entry.Definition.DisplayName} job for a trusted external worker"));
            endpoints.Add(new EndpointDescriptor(
                "GET", "/jobs/{id}",
                "Inspect the canonical job, provenance, hierarchy, and terminal result"));
            endpoints.Add(new EndpointDescriptor(
                "GET", $"/jobs?capability={slug}",
                $"List {entry.Definition.DisplayName} jobs"));
            return endpoints;
        }

        var plugins = entry.Providers.Values.OfType<IPluginProvider>().ToList();
        var schemaPlugin = entry.ActiveProvider as IPluginProvider ?? plugins.FirstOrDefault();

        if (slug == "ai-session")
        {
            endpoints.AddRange(_endpointRegistry.GetEndpoints()
                .Where(endpoint => endpoint.Path.StartsWith("/ai-session", StringComparison.Ordinal)));
        }
        else
        {
            var generateParams = schemaPlugin?.InputParameters
                .Select(kv => new ParameterDescriptor(
                    kv.Key, kv.Value.Type, kv.Value.Required,
                    kv.Value.Description, kv.Value.Default, kv.Value.Enum))
                .ToList() ?? [];

            if (entry.Providers.Count > 1)
            {
                generateParams.Add(new ParameterDescriptor(
                    "provider", "string", false,
                    "Provider to use for this request",
                    entry.DefaultProviderName,
                    entry.Providers.Keys.ToList()));
            }

            endpoints.Add(new EndpointDescriptor(
                "POST", $"/{slug}/generate",
                $"Generate via {schemaPlugin?.DisplayName ?? entry.Definition.DisplayName}",
                generateParams.Count > 0 ? generateParams : null,
                RequestBody: schemaPlugin?.RequestSchema,
                Response: schemaPlugin?.ResponseSchema));

            endpoints.Add(new EndpointDescriptor(
                "GET", $"/{slug}/jobs/{{id}}/output",
                "Download the output for a completed job"));

            if (plugins.Any(p => p.SupportsProgress))
            {
                endpoints.Add(new EndpointDescriptor(
                    "GET", $"/{slug}/jobs/{{id}}/progress",
                    "Get progress and terminal state. Response adds terminal, stage, parsed-object result, service-relative outputs, and links.",
                    [new ParameterDescriptor("waitSeconds", "integer", false,
                        "Server-side terminal long-poll, clamped to 0..60; non-numeric values return 400.", 0)],
                    Response: JobApiResponse.ProgressSchema));
            }

            if (schemaPlugin?.ContractVersion is not null)
            {
                endpoints.Add(new EndpointDescriptor(
                    "GET", $"/{slug}/contract",
                    $"Get the complete {slug} request and response contract"));
                endpoints.Add(new EndpointDescriptor(
                    "GET", $"/{slug}/status",
                    $"Get detailed {slug} provider readiness and model status"));
                endpoints.Add(new EndpointDescriptor(
                    "POST", $"/{slug}/validate",
                    $"Run one synchronous, bounded, job-backed {slug} provider validation",
                    Response: ProviderValidationContract.ResponseSchema));
            }
        }

        // Custom endpoints from ALL registered providers, not just the active one
        var seen = endpoints
            .Select(endpoint => $"{endpoint.Method} {endpoint.Path}")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            foreach (var custom in plugin.GetCustomEndpointManifests())
            {
                if (!seen.Add($"{custom.Method} {custom.Path}")) continue;

                var customParams = custom.Parameters?
                    .Select(kv => new ParameterDescriptor(
                        kv.Key, kv.Value.Type, kv.Value.Required,
                        kv.Value.Description, kv.Value.Default, kv.Value.Enum))
                    .ToList();

                endpoints.Add(new EndpointDescriptor(
                    custom.Method, custom.Path, custom.Description,
                    customParams is { Count: > 0 } ? customParams : null,
                    RequestBody: custom.RequestBody,
                    Response: custom.Response));
            }
        }

        return endpoints;
    }
}
