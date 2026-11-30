using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Auth.Vault;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;

namespace RedCompute.App.Services;

public record ProviderEntityConfig(
    string Id, string Slug, string Name, string Backend,
    string? Icon, string? EndpointUrl, string? ApiKey, string? DefaultModel,
    string Status, string? Description)
{
    public string? ProviderType { get; init; }
    public string? Color { get; init; }
    public string? IconSvgPath { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public JsonElement? Settings { get; init; }
    public string RuntimeBinding { get; init; } = "shared";
    public bool ApiKeyAuthoritative { get; init; }
    /// <summary>Origin RedLeaf bound <see cref="ApiKey"/> to; the key may be sent nowhere else.</summary>
    public string? ApiKeyDestination { get; init; }
    /// <summary>RedLeaf's reason for withholding a stored key (for example a changed endpoint).</summary>
    public string? ApiKeyError { get; init; }
}

public sealed record VaultedProviderCoordinate(string CapabilitySlug, string ProviderName);

/// <summary>
/// Authoritative source for provider configuration. Fetches provider entities from RedLeaf
/// (type=provider) at startup and builds ProviderConfig objects from entity data.settings.
/// Falls back to config.json values for any field not present in the entity, and to a
/// read-only entity-cache.json when RedLeaf is unreachable at boot.
/// </summary>
public class ProviderConfigService
{
    private readonly RedComputeConfig _config;
    private readonly Action<string, Guid?> _log;
    private readonly HttpClient _http;
    private readonly Func<string?> _serviceToken;

    private static readonly string CachePath = ComputeStorage.Current.EntityCache;
    private static readonly string CacheDir = Path.GetDirectoryName(CachePath)!;

    private readonly object _lock = new();
    private Dictionary<string, ProviderEntityConfig> _providers;
    private string? _defaultProviderSlug;

    // Kernel capability slug -> Compute capability slug (capability entity's
    // compute_slug). A null value means the capability is known but has no compute
    // backing (e.g. "entities", "auth") and must never key into config.Capabilities.
    // Provider entities list KERNEL slugs (ai-inference, image-generation) while
    // config.Capabilities is keyed by COMPUTE slugs (ai-session, image-gen).
    private Dictionary<string, string?> _capabilitySlugMap = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _loadedFromRedLeaf;
    private volatile bool _loadedFromCache;
    private volatile bool _legacyMigrationComplete;

    private static readonly Dictionary<string, string> AliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-code"] = "anthropic-direct",
        ["opencode"]    = "opencode-default",
        ["codex"]       = "codex-default",
    };

    public ProviderConfigService(RedComputeConfig config, Action<string, Guid?> log, HttpClient? http = null)
    {
        _config = config;
        _log = log;
        if (http != null)
        {
            _http = http;
            _serviceToken = () => null;
        }
        else
        {
            var (client, token) = CreateServiceClient();
            _http = client;
            _serviceToken = token;
        }
        _providers = new Dictionary<string, ProviderEntityConfig>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Re-fetch provider entities and suite-config from RedLeaf.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        string? providersJson = null;
        string? suiteConfigJson = null;
        string? capabilitiesJson = null;
        try
        {
            var baseUrl = _config.RedLeafUrl.TrimEnd('/');
            RefreshServiceAuthorization();

            providersJson = await _http.GetStringAsync($"{baseUrl}/api/entities?type=provider&limit=100", ct);
            var parsed = ParseProviders(providersJson);
            try
            {
                var secretsJson = await _http.GetStringAsync(
                    $"{baseUrl}/api/internal/compute/provider-secrets", ct);
                parsed = ApplyProviderSecrets(parsed, secretsJson);
                foreach (var withheld in parsed.Where(p => p.ApiKeyError != null))
                    _log($"[ProviderConfig] Provider '{withheld.Slug}' key withheld by RedLeaf: {withheld.ApiKeyError}", null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _log($"[ProviderConfig] Provider secret snapshot unavailable; keeping current runtime credentials: {ex.Message}", null);
            }
            if (parsed.Count == 0)
            {
                _log("[ProviderConfig] RedLeaf returned no provider entities; keeping current providers", null);
            }
            else
            {
                var dict = parsed.ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
                lock (_lock) { _providers = dict; }
                _loadedFromRedLeaf = true;
                _log($"[ProviderConfig] Loaded {parsed.Count} provider(s) from RedLeaf", null);
            }

            try
            {
                suiteConfigJson = await _http.GetStringAsync($"{baseUrl}/api/entities?type=suite-config&limit=1", ct);
                var defaultSlug = ParseDefaultProviderFromSuiteConfig(suiteConfigJson, parsed);
                if (defaultSlug != null)
                {
                    lock (_lock) { _defaultProviderSlug = defaultSlug; }
                    _log($"[ProviderConfig] Default provider from suite-config: {defaultSlug}", null);
                }
                else if (parsed.Count > 0)
                {
                    // A fresh read that no longer resolves (cleared, or the provider was removed)
                    // supersedes the earlier value; keeping it would run on a stale default.
                    string? stale;
                    lock (_lock) { stale = _defaultProviderSlug; _defaultProviderSlug = null; }
                    if (stale != null)
                        _log($"[ProviderConfig] Suite-config default provider '{stale}' no longer resolves; using the fallback order", null);
                }
            }
            catch { /* suite-config is optional */ }

            try
            {
                capabilitiesJson = await _http.GetStringAsync($"{baseUrl}/api/entities?type=capability&limit=100", ct);
                var map = ParseCapabilitySlugMap(capabilitiesJson);
                if (map.Count > 0)
                    lock (_lock) { _capabilitySlugMap = map; }
            }
            catch { /* mapping is best-effort; ApplyToConfig only trusts explicit entries */ }

            if (_loadedFromRedLeaf)
                WriteCache(providersJson!, suiteConfigJson, capabilitiesJson);
        }
        catch (Exception ex)
        {
            _log($"[ProviderConfig] Failed to fetch provider entities; keeping the current entity snapshot: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Re-reads only the installation's default provider (suite-config <c>default_provider</c>):
    /// RedLeaf sets it when onboarding's Connect AI chooses a provider, after this process loaded
    /// its snapshot, so without this the default stayed the fallback order's first provider
    /// (Claude Code) until a restart, and Code's New Session preselected it (Linux e2e,
    /// 2026-11-09). One request, bounded by <paramref name="timeout"/>; any failure keeps the
    /// current default.
    /// </summary>
    public async Task RefreshDefaultProviderAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        List<ProviderEntityConfig> providers;
        lock (_lock) { providers = _providers.Values.ToList(); }
        if (providers.Count == 0) return;
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(timeout);
            RefreshServiceAuthorization();
            var json = await _http.GetStringAsync(
                $"{_config.RedLeafUrl.TrimEnd('/')}/api/entities?type=suite-config&limit=1", bounded.Token);
            if (!TryReadSuiteConfig(json)) return;
            var slug = ParseDefaultProviderFromSuiteConfig(json, providers);
            string? before;
            lock (_lock) { before = _defaultProviderSlug; _defaultProviderSlug = slug; }
            if (!string.Equals(before, slug, StringComparison.OrdinalIgnoreCase))
                _log($"[ProviderConfig] Default provider from suite-config: {slug ?? "(none; fallback order)"}", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Keep the current default; the next call tries again.
        }
    }

    /// <summary>True when <paramref name="json"/> is a readable suite-config listing (an empty one included).</summary>
    private static bool TryReadSuiteConfig(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                || doc.RootElement.ValueKind == JsonValueKind.Object && TryFindArray(doc.RootElement, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public bool LoadedFromRedLeaf => _loadedFromRedLeaf;
    public bool LoadedFromCache => _loadedFromCache;

    /// <summary>
    /// Transfers any pre-vault API keys to RedLeaf. RedLeaf never overwrites an existing
    /// vaulted value, and the response never echoes plaintext.
    /// </summary>
    public async Task<bool> ImportLegacyApiKeysAsync(CancellationToken ct = default)
    {
        // Once every legacy coordinate has been accepted by RedLeaf, never offer the
        // in-memory copies again. ApplyToConfig hydrates those same properties from the
        // vault, so inspecting ApiKey alone cannot distinguish legacy input from an
        // authoritative runtime value. Re-importing it would resurrect a credential
        // after the user deliberately cleared the vault.
        if (_legacyMigrationComplete) return false;

        var items = _config.Capabilities.SelectMany(capability =>
            capability.Value.Providers
                .Where(provider => !string.IsNullOrEmpty(provider.Value.ApiKey))
                .Select(provider => new
                {
                    capabilitySlug = capability.Key,
                    providerName = provider.Key,
                    providerType = provider.Value.Type,
                    apiKey = provider.Value.ApiKey,
                }))
            .ToList();
        if (items.Count == 0) return false;

        try
        {
            RefreshServiceAuthorization();
            var baseUrl = _config.RedLeafUrl.TrimEnd('/');
            using var response = await _http.PostAsJsonAsync(
                $"{baseUrl}/api/internal/compute/provider-secrets/import", new { items }, ct);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var accepted = result.RootElement.TryGetProperty("accepted", out var acceptedItems)
                && acceptedItems.ValueKind == JsonValueKind.Array
                ? acceptedItems.GetArrayLength()
                : 0;
            var missing = result.RootElement.TryGetProperty("missing", out var missingItems)
                && missingItems.ValueKind == JsonValueKind.Array
                ? missingItems.GetArrayLength()
                : 0;
            if (accepted == items.Count && missing == 0)
                _legacyMigrationComplete = true;
            _log($"[ProviderConfig] Legacy credential migration accepted {accepted} provider(s); {missing} unmatched", null);
            return accepted > 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log($"[ProviderConfig] Legacy credential migration deferred: {ex.Message}", null);
            return false;
        }
    }

    /// <summary>
    /// Single blocking attempt at entity sync for startup. Tries RedLeaf first, then
    /// falls back to the entity cache. Returns true if either source provided data.
    /// </summary>
    public async Task<bool> InitialSyncAsync(CancellationToken ct = default)
    {
        await RefreshAsync(ct);
        if (_loadedFromRedLeaf) return true;

        if (TryLoadFromCache())
        {
            _loadedFromCache = true;
            return true;
        }

        _log("[ProviderConfig] No entity data available (RedLeaf offline, no cache); provider catalog remains empty", null);
        return false;
    }

    /// <summary>
    /// Background retry loop — keeps trying until RedLeaf is reached at least once.
    /// Safe to fire-and-forget after InitialSyncAsync.
    ///
    /// Deliberate limitation (audit W10): a late first success refreshes the provider
    /// entity snapshot but does NOT re-run ApplyToConfig — capability provider configs
    /// keep their boot values (cache or config.json) until the next restart. Mutating
    /// ProviderConfig objects that running backends already hold (serverPath, ports)
    /// mid-flight is riskier than one boot of possibly-stale settings; kernel-relayed
    /// settings PUTs still apply live edits in the meantime.
    /// </summary>
    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (_loadedFromRedLeaf) return;

        var delay = TimeSpan.FromSeconds(2);
        var maxDelay = TimeSpan.FromSeconds(30);
        var attempt = 0;

        while (!ct.IsCancellationRequested && !_loadedFromRedLeaf)
        {
            attempt++;
            await RefreshAsync(ct);
            if (_loadedFromRedLeaf)
            {
                if (attempt > 1)
                    _log($"[ProviderConfig] Provider list recovered from RedLeaf after {attempt} attempt(s)", null);
                return;
            }

            var snapshotState = _loadedFromCache
                ? $"Serving {_providers.Count} cached provider(s)"
                : "Provider entity catalog is empty";
            _log($"[ProviderConfig] {snapshotState}; " +
                 $"RedLeaf fetch not yet succeeded (attempt {attempt}), retrying in {delay.TotalSeconds:0}s", null);

            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
        }
    }

    /// <summary>
    /// Overlay entity-derived provider settings onto the in-memory config. Entity values
    /// win; config.json values fill any gaps. Call after InitialSyncAsync and before
    /// InitializeCapabilities.
    /// </summary>
    public void ApplyToConfig(RedComputeConfig config)
    {
        Dictionary<string, ProviderEntityConfig> snapshot;
        Dictionary<string, string?> slugMap;
        lock (_lock) { snapshot = _providers; slugMap = _capabilitySlugMap; }

        foreach (var entity in snapshot.Values)
        {
            // An OpenCode profile configures just the process that selected it.
            if (entity.Capabilities.Count == 0 || SharedOpenCodeSettings(entity) is not null) continue;

            foreach (var kernelSlug in entity.Capabilities)
            {
                // Entities carry kernel capability slugs; config.Capabilities is keyed
                // by compute slugs. Translate via the capability entities' compute_slug.
                var mapped = slugMap.TryGetValue(kernelSlug, out var mappedSlug);
                if (mapped && mappedSlug == null) continue; // known non-compute capability
                var capSlug = mapped ? mappedSlug! : kernelSlug;

                if (!config.Capabilities.TryGetValue(capSlug, out var cap))
                {
                    // Without an explicit mapping, an unknown slug must not fabricate a
                    // capability -- an untranslated kernel slug (ai-inference) would
                    // otherwise become a phantom entry shadowing the real one (ai-session).
                    if (!mapped) continue;
                    cap = new CapabilityConfig();
                    config.Capabilities[capSlug] = cap;
                }

                var entityType = entity.ProviderType ?? entity.Backend;
                var providerName = entity.RuntimeBinding.Equals("dedicated", StringComparison.OrdinalIgnoreCase)
                    ? entity.Slug
                    : FindMatchingProviderName(cap, entityType, entity);
                providerName ??= entity.Slug;
                if (!cap.Providers.TryGetValue(providerName, out var provider))
                {
                    provider = new ProviderConfig { Type = entityType };
                    cap.Providers[providerName] = provider;
                }

                ApplyEntityToProvider(entity, provider);
                if (IsUnifiedAntigravity(entity) && !snapshot.ContainsKey("antigravity-personal"))
                    MigrateAntigravityConfig(cap, provider);
            }
        }
    }

    internal static bool IsUnifiedAntigravity(ProviderEntityConfig entity)
        => entity.Slug == "antigravity-api" && entity.ProviderType == "Antigravity"
            && entity.Settings is { } settings && GetSettingString(settings, "credential_routing") == "unified";

    private static bool ReplacesAntigravityReference(ProviderEntityConfig entity, string reference)
        => IsUnifiedAntigravity(entity) && (reference.Equals("antigravity-personal", StringComparison.OrdinalIgnoreCase)
            || reference.Equals(GetSettingString(entity.Settings!.Value, "legacy_google_provider_id"), StringComparison.OrdinalIgnoreCase));

    private static void MigrateAntigravityConfig(CapabilityConfig capability, ProviderConfig unified)
    {
        if (!capability.Providers.Remove("antigravity-personal", out var legacy))
            return;

        unified.Extra ??= [];
        if (legacy.Extra is { } old)
        {
            if (old.TryGetValue("owner_user_id", out var owner) && owner is not null)
                unified.Extra["legacy_google_owner"] = owner;
            if (old.TryGetValue("cli_path", out var cli) && cli is not null)
                unified.Extra.TryAdd("cli_path", cli);
        }
        if (unified.Extra.GetValueOrDefault("auth_mode")?.ToString() == "agent-platform")
            unified.Extra.TryAdd("connection", "agent-platform");
        unified.Extra.Remove("auth_mode");
        if (capability.ActiveProvider == "antigravity-personal")
            capability.ActiveProvider = "antigravity-api";
    }

    public IReadOnlyList<VaultedProviderCoordinate> GetVaultedConfigProviderCoordinates(
        RedComputeConfig config)
    {
        Dictionary<string, ProviderEntityConfig> snapshot;
        Dictionary<string, string?> slugMap;
        lock (_lock) { snapshot = _providers; slugMap = _capabilitySlugMap; }
        var result = new List<VaultedProviderCoordinate>();

        foreach (var entity in snapshot.Values.Where(provider => !string.IsNullOrEmpty(provider.ApiKey)))
        {
            if (SharedOpenCodeSettings(entity) is not null) continue;
            foreach (var kernelSlug in entity.Capabilities)
            {
                var mapped = slugMap.TryGetValue(kernelSlug, out var mappedSlug);
                if (mapped && mappedSlug == null) continue;
                var capabilitySlug = mapped ? mappedSlug! : kernelSlug;
                if (!config.Capabilities.TryGetValue(capabilitySlug, out var capability)) continue;
                var providerName = entity.RuntimeBinding.Equals("dedicated", StringComparison.OrdinalIgnoreCase)
                    ? (capability.Providers.ContainsKey(entity.Slug) ? entity.Slug : null)
                    : FindMatchingProviderName(
                        capability, entity.ProviderType ?? entity.Backend, entity);
                if (providerName != null)
                    result.Add(new VaultedProviderCoordinate(capabilitySlug, providerName));
            }
        }

        return result.Distinct().ToList();
    }

    /// <summary>
    /// Resolve a provider reference for a capability to the config provider name.
    /// Accepts either the config name itself (local-wsl) or a provider entity slug
    /// (tts-local): the kernel keys its settings relays by entity slug, which need
    /// not match Compute's provider names. Returns null when neither resolves.
    /// </summary>
    public string? ResolveProviderName(CapabilityConfig cap, string reference)
    {
        if (cap.Providers.ContainsKey(reference)) return reference;

        Dictionary<string, ProviderEntityConfig> snapshot;
        lock (_lock) { snapshot = _providers; }
        if (!snapshot.TryGetValue(reference, out var entity) || SharedOpenCodeSettings(entity) is not null)
            return null;

        if (entity.RuntimeBinding.Equals("dedicated", StringComparison.OrdinalIgnoreCase))
            return cap.Providers.ContainsKey(entity.Slug) ? entity.Slug : null;

        var entityType = entity.ProviderType ?? entity.Backend;
        return FindMatchingProviderName(cap, entityType, entity);
    }

    public ProviderEntityConfig Resolve(string slug)
    {
        Dictionary<string, ProviderEntityConfig> snapshot;
        lock (_lock) { snapshot = _providers; }

        if (snapshot.TryGetValue(slug, out var exact)) return exact;
        if (snapshot.TryGetValue("antigravity-api", out var unified) && ReplacesAntigravityReference(unified, slug))
            return unified;

        if (AliasMap.TryGetValue(slug, out var aliasSlug) && snapshot.TryGetValue(aliasSlug, out var aliased))
            return aliased;

        return new ProviderEntityConfig(slug, slug, slug, slug, null, null, null, null, "active", null);
    }

    public bool HasSharedOpenCodeProfile(string reference)
        => SharedOpenCodeSettings(Resolve(ResolveReference(reference))) is not null;

    /// <summary>Creates a runtime-only profile. The credential never enters the persisted backend config.</summary>
    public ProviderConfig? ResolveSharedOpenCodeProfile(string reference)
    {
        var provider = Resolve(ResolveReference(reference));
        if (SharedOpenCodeSettings(provider) is not { } settings) return null;

        return new ProviderConfig
        {
            Type = provider.ProviderType ?? "OpenCode",
            EntityId = provider.Id,
            EntitySlug = provider.Slug,
            DisplayName = provider.Name,
            Backend = provider.Backend,
            RuntimeBinding = provider.RuntimeBinding,
            Endpoint = provider.EndpointUrl,
            Model = provider.DefaultModel,
            KeyBinding = provider is { ApiKeyAuthoritative: true, ApiKey: { Length: > 0 } key, ApiKeyDestination: { } destination }
                ? new ProviderKeyBinding(key, destination)
                : null,
            Extra = new Dictionary<string, object?> { ["opencode"] = settings.GetRawText() },
        };
    }

    internal static IReadOnlyList<ModelInfo>? GetSharedOpenCodeModels(ProviderEntityConfig provider)
    {
        if (SharedOpenCodeSettings(provider) is not { } settings) return null;
        if (settings.ValueKind != JsonValueKind.Object
            || GetSettingString(settings, "id") is not { Length: > 0 } id
            || !settings.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object)
            return [];

        return models.EnumerateObject()
            .Where(model => model.Value.ValueKind == JsonValueKind.Object)
            .Select(model => new ModelInfo
            {
                Id = id + "/" + model.Name,
                Name = GetSettingString(model.Value, "name") ?? model.Name,
            }).ToArray();
    }

    private static JsonElement? SharedOpenCodeSettings(ProviderEntityConfig provider)
        => provider.Backend.Equals("opencode", StringComparison.OrdinalIgnoreCase)
            && provider.RuntimeBinding.Equals("shared", StringComparison.OrdinalIgnoreCase)
            && provider.Settings is { ValueKind: JsonValueKind.Object } settings && settings.TryGetProperty("opencode", out var profile)
                ? profile
                : null;

    /// <summary>Normalize an entity reference (ID, slug, or legacy backend alias) to its provider slug.</summary>
    public string ResolveReference(string reference)
    {
        Dictionary<string, ProviderEntityConfig> snapshot;
        lock (_lock) { snapshot = _providers; }

        var entity = snapshot.Values.FirstOrDefault(p =>
            string.Equals(p.Id, reference, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Slug, reference, StringComparison.OrdinalIgnoreCase));
        if (entity != null) return entity.Slug;
        if (snapshot.TryGetValue("antigravity-api", out var unified) && ReplacesAntigravityReference(unified, reference))
            return unified.Slug;

        return AliasMap.TryGetValue(reference, out var aliasSlug) ? aliasSlug : reference;
    }

    /// <summary>Fallback order when no default resolves: Claude Code, then Codex, then by slug.</summary>
    private static readonly string[] FallbackPreference = ["anthropic-direct", "codex-default"];

    private static ProviderEntityConfig? FirstActiveByPreference(IEnumerable<ProviderEntityConfig> providers)
        => providers
            .Where(p => p.Status == "active")
            .OrderBy(p =>
            {
                var rank = Array.FindIndex(FallbackPreference,
                    slug => string.Equals(slug, p.Slug, StringComparison.OrdinalIgnoreCase));
                return rank < 0 ? FallbackPreference.Length : rank;
            })
            .ThenBy(p => p.Slug, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    public ProviderEntityConfig GetDefault()
    {
        Dictionary<string, ProviderEntityConfig> snapshot;
        string? defaultSlug;
        lock (_lock) { snapshot = _providers; defaultSlug = _defaultProviderSlug; }

        if (defaultSlug != null && snapshot.TryGetValue(defaultSlug, out var configured))
            return configured;

        var first = FirstActiveByPreference(snapshot.Values);
        if (first != null) return first;

        return new ProviderEntityConfig("", "", "", "", null, null, null, null, "disabled", null);
    }

    public string DefaultProviderSlug
    {
        get
        {
            lock (_lock)
            {
                return _defaultProviderSlug
                    ?? FirstActiveByPreference(_providers.Values)?.Slug
                    ?? "";
            }
        }
    }

    public IReadOnlyList<ProviderEntityConfig> GetAll()
    {
        lock (_lock) { return _providers.Values.Where(p => p.Status == "active").ToList(); }
    }

    // ---- entity → ProviderConfig mapping -------------------------------------------------------

    internal static string? FindMatchingProviderName(CapabilityConfig cap, string entityType, ProviderEntityConfig entity)
    {
        // A dedicated instance is its own entity's runtime, never a shared profile's: matching a
        // shared entity onto it would rewrite its identity and account settings.
        var matches = cap.Providers
            .Where(p => string.Equals(p.Value.Type, entityType, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(p.Value.RuntimeBinding, "dedicated", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1) return matches[0].Key;
        if (matches.Count == 0) return null;

        // Multiple providers of the same type — disambiguate by backendPort
        if (entity.Settings is { } settings)
        {
            var entityPort = GetSettingInt(settings, "backendPort");
            if (entityPort.HasValue)
            {
                var portMatch = matches.FirstOrDefault(m => m.Value.BackendPort == entityPort.Value);
                if (portMatch.Key != null) return portMatch.Key;
            }
        }

        return matches[0].Key;
    }

    internal static void ApplyEntityToProvider(ProviderEntityConfig entity, ProviderConfig provider)
    {
        if (entity.ProviderType != null) provider.Type = entity.ProviderType;
        provider.EntityId = entity.Id;
        provider.EntitySlug = entity.Slug;
        provider.DisplayName = entity.Name;
        provider.Backend = entity.Backend;
        provider.RuntimeBinding = entity.RuntimeBinding;
        if (entity.ApiKeyAuthoritative)
        {
            provider.ApiKey = entity.ApiKey;
            // One reference swap keeps the key and its destination consistent for readers.
            provider.KeyBinding = !string.IsNullOrEmpty(entity.ApiKey) && entity.ApiKeyDestination != null
                ? new ProviderKeyBinding(entity.ApiKey, entity.ApiKeyDestination)
                : null;
        }
        if (!string.IsNullOrWhiteSpace(entity.DefaultModel)) provider.Model = entity.DefaultModel;
        if (!string.IsNullOrWhiteSpace(entity.EndpointUrl)) provider.Endpoint = entity.EndpointUrl;

        if (entity.Settings is not { } settings) return;

        if (GetSettingString(settings, "serverPath") is { } sp) provider.ServerPath = sp;
        if (GetSettingString(settings, "venvPath") is { } vp) provider.VenvPath = vp;
        if (GetSettingInt(settings, "backendPort") is { } bp) provider.BackendPort = bp;
        if (GetSettingString(settings, "wslDistro") is { } wd) provider.WslDistro = wd;
        if (GetSettingString(settings, "model") is { } m) provider.Model = m;
        if (GetSettingString(settings, "endpoint") is { } ep) provider.Endpoint = ep;
        if (GetSettingString(settings, "modelRevision") is { } mr) provider.ModelRevision = mr;
        if (GetSettingString(settings, "calibrationRevision") is { } cr) provider.CalibrationRevision = cr;
        if (GetSettingInt(settings, "timeoutSeconds") is { } ts) provider.TimeoutSeconds = ts;
        if (GetSettingString(settings, "launchCommand") is { } lc) provider.LaunchCommand = lc;
        if (GetSettingString(settings, "voicesBasePath") is { } vbp) provider.VoicesBasePath = vbp;
        if (GetSettingString(settings, "healthEndpoint") is { } he) provider.HealthEndpoint = he;
        if (GetSettingInt(settings, "startupTimeoutSeconds") is { } sts) provider.StartupTimeoutSeconds = sts;
        if (GetSettingString(settings, "apiKey") is { } ak) provider.ApiKey = ak;
        if (GetSettingString(settings, "podId") is { } pi) provider.PodId = pi;
        if (GetSettingInt(settings, "gpuCount") is { } gc) provider.GpuCount = gc;
        if (GetSettingBool(settings, "autoStopOnExit") is { } ase) provider.AutoStopOnExit = ase;

        if (settings.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object)
        {
            provider.Extra ??= new Dictionary<string, object?>();
            foreach (var prop in extra.EnumerateObject())
            {
                if (string.Equals(prop.Name, "model", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                    provider.Model = prop.Value.GetString();
                else
                    provider.Extra[prop.Name] = ExtractJsonValue(prop.Value);
            }
        }

        // Any settings keys not in the known set go to Extra
        var knownKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "serverPath", "venvPath", "backendPort", "wslDistro", "model",
            "endpoint", "modelRevision", "calibrationRevision", "timeoutSeconds", "launchCommand",
            "voicesBasePath", "healthEndpoint", "startupTimeoutSeconds",
            "apiKey", "podId", "gpuCount", "autoStopOnExit", "extra"
        };
        foreach (var prop in settings.EnumerateObject())
        {
            if (knownKeys.Contains(prop.Name)) continue;
            provider.Extra ??= new Dictionary<string, object?>();
            provider.Extra[prop.Name] = ExtractJsonValue(prop.Value);
        }
    }

    private static object? ExtractJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number when el.TryGetInt32(out var n) => n,
        JsonValueKind.Number => el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => el.GetRawText(),
    };

    private static string? GetSettingString(JsonElement settings, string key)
        => settings.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetSettingInt(JsonElement settings, string key)
    {
        if (!settings.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(v.GetString(), out var n) => n,
            _ => null,
        };
    }

    private static bool? GetSettingBool(JsonElement settings, string key)
    {
        if (!settings.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.GetString(), out var b) => b,
            _ => null,
        };
    }

    // ---- entity cache --------------------------------------------------------------------------

    private void WriteCache(string providersJson, string? suiteConfigJson, string? capabilitiesJson)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var envelope = JsonSerializer.Serialize(new { providers = providersJson, suiteConfig = suiteConfigJson, capabilities = capabilitiesJson });
            File.WriteAllText(CachePath, envelope);
            _log($"[ProviderConfig] Entity cache written to {CachePath}", null);
        }
        catch (Exception ex)
        {
            _log($"[ProviderConfig] Failed to write entity cache: {ex.Message}", null);
        }
    }

    private bool TryLoadFromCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return false;

            var cacheJson = File.ReadAllText(CachePath);
            using var doc = JsonDocument.Parse(cacheJson);

            var providersRaw = doc.RootElement.TryGetProperty("providers", out var pv) && pv.ValueKind == JsonValueKind.String
                ? pv.GetString() : null;
            if (string.IsNullOrWhiteSpace(providersRaw)) return false;

            var parsed = ParseProviders(providersRaw);
            if (parsed.Count == 0) return false;

            var dict = parsed.ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
            lock (_lock) { _providers = dict; }

            var suiteConfigRaw = doc.RootElement.TryGetProperty("suiteConfig", out var sv) && sv.ValueKind == JsonValueKind.String
                ? sv.GetString() : null;
            if (suiteConfigRaw != null)
            {
                var slug = ParseDefaultProviderFromSuiteConfig(suiteConfigRaw, parsed);
                if (slug != null)
                    lock (_lock) { _defaultProviderSlug = slug; }
            }

            var capabilitiesRaw = doc.RootElement.TryGetProperty("capabilities", out var cv) && cv.ValueKind == JsonValueKind.String
                ? cv.GetString() : null;
            if (capabilitiesRaw != null)
            {
                var map = ParseCapabilitySlugMap(capabilitiesRaw);
                if (map.Count > 0)
                    lock (_lock) { _capabilitySlugMap = map; }
            }

            _log($"[ProviderConfig] Loaded {parsed.Count} provider(s) from entity cache", null);
            return true;
        }
        catch (Exception ex)
        {
            _log($"[ProviderConfig] Failed to read entity cache: {ex.Message}", null);
            return false;
        }
    }

    // ---- suite-config parsing ------------------------------------------------------------------

    private static string? ParseDefaultProviderFromSuiteConfig(string json, List<ProviderEntityConfig> providers)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (root.ValueKind != JsonValueKind.Object || !TryFindArray(root, out array)) return null;

            foreach (var item in array.EnumerateArray())
            {
                var data = item;
                if (item.TryGetProperty("data", out var d))
                {
                    if (d.ValueKind == JsonValueKind.Object) data = d;
                    else if (d.ValueKind == JsonValueKind.String)
                    {
                        var raw = d.GetString();
                        if (!string.IsNullOrWhiteSpace(raw))
                            using (var dd = JsonDocument.Parse(raw)) { data = dd.RootElement.Clone(); }
                    }
                }

                var refValue = GetString(data, "default_provider");
                if (string.IsNullOrWhiteSpace(refValue)) continue;

                var match = providers.FirstOrDefault(p =>
                    string.Equals(p.Id, refValue, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match.Slug;

                match = providers.FirstOrDefault(p =>
                    string.Equals(p.Slug, refValue, StringComparison.OrdinalIgnoreCase)
                    || ReplacesAntigravityReference(p, refValue));
                if (match != null) return match.Slug;
            }
        }
        catch { }
        return null;
    }

    // ---- RedLeaf response parsing --------------------------------------------------------------

    private static List<ProviderEntityConfig> ParseProviders(string json)
    {
        var result = new List<ProviderEntityConfig>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
                array = root;
            else if (root.ValueKind != JsonValueKind.Object || !TryFindArray(root, out array))
                return result;

            foreach (var item in array.EnumerateArray())
            {
                var p = ParseOne(item);
                if (p != null) result.Add(p);
            }
        }
        catch (JsonException) { }
        return result;
    }

    internal static List<ProviderEntityConfig> ApplyProviderSecrets(
        List<ProviderEntityConfig> providers, string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Provider secret snapshot has no items array.");

        var byId = new Dictionary<string, (string? ApiKey, string? Destination, string? Error)>(
            StringComparer.OrdinalIgnoreCase);
        var bySlug = new Dictionary<string, (string? ApiKey, string? Destination, string? Error)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            var destination = GetString(item, "boundDestination");
            // A key without a bound destination is never released into the runtime.
            var apiKey = destination is null ? null : GetString(item, "apiKey");
            var error = GetString(item, "keyErrorMessage") ?? GetString(item, "keyError");
            var id = GetString(item, "id");
            var slug = GetString(item, "slug");
            if (!string.IsNullOrEmpty(id)) byId[id] = (apiKey, destination, error);
            if (!string.IsNullOrEmpty(slug)) bySlug[slug] = (apiKey, destination, error);
        }

        return providers.Select(provider =>
        {
            if (byId.TryGetValue(provider.Id, out var secret)
                || bySlug.TryGetValue(provider.Slug, out secret))
                return provider with
                {
                    ApiKey = secret.ApiKey,
                    ApiKeyAuthoritative = true,
                    ApiKeyDestination = secret.ApiKey is null ? null : secret.Destination,
                    ApiKeyError = secret.Error,
                };
            return provider;
        }).ToList();
    }

    private static (HttpClient Client, Func<string?> Token) CreateServiceClient()
    {
        // The one JwtService RedCompute builds when its server starts (vault or shared key, decided once
        // there). This service is created earlier, so the badge is looked up per call, never fixed here.
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        return (client, () =>
        {
            try { return BadgeSigning.Shared.GenerateServiceAccessToken("redcompute"); }
            catch (VaultUnavailableException) { return null; } // the call goes out unauthenticated and fails plainly
        });
    }

    private void RefreshServiceAuthorization()
    {
        var token = _serviceToken();
        if (token == null) return;
        _http.DefaultRequestHeaders.Remove("Authorization");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {token}");
    }

    private static bool TryFindArray(JsonElement obj, out JsonElement array)
    {
        foreach (var key in new[] { "items", "entities", "results", "data" })
        {
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array)
            {
                array = v;
                return true;
            }
        }
        array = default;
        return false;
    }

    private static ProviderEntityConfig? ParseOne(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        var id   = GetString(item, "id")   ?? GetString(item, "slug") ?? "";
        var slug = GetString(item, "slug") ?? id;
        var name = GetString(item, "name") ?? slug;

        JsonDocument? dataDoc = null;
        try
        {
            var data = item;
            if (item.TryGetProperty("data", out var d))
            {
                if (d.ValueKind == JsonValueKind.Object) data = d;
                else if (d.ValueKind == JsonValueKind.String)
                {
                    var raw = d.GetString();
                    if (!string.IsNullOrWhiteSpace(raw)) { dataDoc = JsonDocument.Parse(raw); data = dataDoc.RootElement; }
                }
            }

            var backend = GetString(data, "backend") ?? GetString(data, "provider_type");
            if (string.IsNullOrWhiteSpace(backend)) return null;

            JsonElement? settings = null;
            if (data.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object)
                settings = s.Clone();

            var apiKey = GetString(data, "api_key");
            if (apiKey is "***" or "[REDACTED]") apiKey = null;

            return new ProviderEntityConfig(
                Id:           id,
                Slug:         slug!,
                Name:         name!,
                Backend:      backend!,
                Icon:         GetString(data, "icon"),
                EndpointUrl:  GetString(data, "endpoint_url"),
                ApiKey:       apiKey,
                DefaultModel: GetString(data, "default_model"),
                Status:       GetString(data, "status") ?? "active",
                Description:  GetString(data, "description"))
            {
                ProviderType = GetString(data, "provider_type") ?? GetString(data, "kind"),
                Color = GetString(data, "color"),
                IconSvgPath = GetString(data, "icon_svg_path"),
                Capabilities = ParseCapabilities(data),
                Settings = settings,
                RuntimeBinding = GetString(data, "runtime_binding") ?? "shared",
            };
        }
        catch (JsonException) { return null; }
        finally { dataDoc?.Dispose(); }
    }

    private static IReadOnlyList<string> ParseCapabilities(JsonElement data)
    {
        if (!data.TryGetProperty("capabilities", out var caps))
            return Array.Empty<string>();

        if (caps.ValueKind == JsonValueKind.String)
        {
            var s = caps.GetString();
            return string.IsNullOrWhiteSpace(s) ? Array.Empty<string>() : [s];
        }

        if (caps.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var el in caps.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s);
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                var s = GetString(el, "slug") ?? GetString(el, "name");
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s);
            }
        }
        return result;
    }

    /// <summary>
    /// Builds kernel-slug -> compute-slug from capability entities. Entries whose
    /// entity has no compute_slug map to null: the capability exists in the kernel
    /// but has no Compute backing, so it must never be created in config.Capabilities.
    /// </summary>
    private static Dictionary<string, string?> ParseCapabilitySlugMap(string json)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array) array = root;
            else if (root.ValueKind != JsonValueKind.Object || !TryFindArray(root, out array)) return map;

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var slug = GetString(item, "slug");
                if (string.IsNullOrWhiteSpace(slug)) continue;

                var data = item;
                if (item.TryGetProperty("data", out var d))
                {
                    if (d.ValueKind == JsonValueKind.Object) data = d;
                    else if (d.ValueKind == JsonValueKind.String)
                    {
                        var raw = d.GetString();
                        if (!string.IsNullOrWhiteSpace(raw))
                            using (var dd = JsonDocument.Parse(raw)) { data = dd.RootElement.Clone(); }
                    }
                }

                var computeSlug = GetString(data, "compute_slug");
                map[slug] = string.IsNullOrWhiteSpace(computeSlug) ? null : computeSlug;
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static string? GetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
