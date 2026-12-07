using System.Text.Json;
using RedCompute.Core.Discovery;
using RedCompute.Core.Providers;

namespace RedCompute.App.Services;

/// <summary>Why a call was refused before it ran: the HTTP status and code <c>/{slug}/generate</c> answers with.</summary>
public sealed record PreflightFailure(int Status, string Code, string Message);

/// <summary>
/// The checks that come before any call of a capability, shared by <c>/{slug}/generate</c> and the ephemeral calls so the
/// two cannot drift apart: the capability exists and is awake, the provider can be found, the input fits the provider's
/// schema, and the provider is running. They are pure: none of them needs an HTTP request or builds an HTTP answer.
/// <para>
/// What stays in the route is choosing a provider from a request (<see cref="Api.ProviderResolver"/>: the
/// <c>provider</c> member, <c>X-Provider</c>, placement on a remote node). It answers with <c>IResult</c>s that carry
/// node details, which a status, a code and a message cannot express without changing what <c>/generate</c> returns.
/// </para>
/// </summary>
public static class CapabilityPreflight
{
    /// <summary>The capability's entry, or why there is none to use (not configured, sleeping).</summary>
    public static PreflightFailure? FindEntry(CapabilityRegistry registry, string slug, out CapabilityEntry? entry)
    {
        entry = registry.Get(slug);
        if (entry == null)
            return new PreflightFailure(503, "provider_not_configured", $"Capability '{slug}' is not configured");
        if (entry.IsSleeping)
            return new PreflightFailure(503, "capability_sleeping", $"'{slug}' is sleeping. Wake it via POST /control/wake/{slug}");
        return null;
    }

    /// <summary>
    /// One of node zero's providers by exact name. Unlike a request's provider, which falls back to the capability's
    /// active one, a name that is not there finds nothing.
    /// </summary>
    public static IBackendProvider? FindProviderByName(CapabilityEntry entry, string? name)
        => !string.IsNullOrWhiteSpace(name) && entry.Providers.TryGetValue(name, out var provider) ? provider : null;

    /// <summary>Resolves an exact backend name or a unique entity slug bound to a local provider.</summary>
    public static IBackendProvider? FindProviderByReference(CapabilityEntry entry, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var matches = entry.Providers.Where(pair => string.Equals(pair.Key, reference, StringComparison.Ordinal)
            || string.Equals(entry.Config.Providers.GetValueOrDefault(pair.Key)?.EntitySlug, reference, StringComparison.Ordinal))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value : null;
    }

    /// <summary>The fields the provider's schema and its own validation reject; empty when the input is acceptable.</summary>
    public static Dictionary<string, string> Validate(IBackendProvider provider, Dictionary<string, object?> body)
    {
        if (provider is not IPluginProvider plugin) return new();
        var errors = ValidateAgainstSchema(body, plugin.InputParameters);
        foreach (var kv in plugin.ValidateParameters(body)) errors[kv.Key] = kv.Value;
        return errors;
    }

    /// <summary>
    /// A fresh Running reading from the status poll admits at once; otherwise the provider is asked, so a provider known
    /// to be down is confirmed down and one started since is admitted.
    /// </summary>
    public static Task<BackendStatus> AdmitAsync(CapabilityRegistry registry, IBackendProvider provider, CancellationToken ct = default)
        => registry.ProviderStatuses.AdmissionStatusAsync(provider, ct);

    internal static Dictionary<string, string> ValidateAgainstSchema(
        Dictionary<string, object?> body, Dictionary<string, ParameterSchema> schema)
    {
        var errors = new Dictionary<string, string>();
        foreach (var (name, param) in schema)
        {
            if (!param.Required) continue;
            var present = !IsEmpty(body.GetValueOrDefault(name));
            if (!present && param.Type == "file")
                present = !IsEmpty(body.GetValueOrDefault(name + "_base64"));
            if (!present)
                errors[name] = "required";
        }
        return errors;
    }

    private static bool IsEmpty(object? val)
    {
        if (val == null) return true;
        if (val is string s) return string.IsNullOrWhiteSpace(s);
        if (val is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Null || je.ValueKind == JsonValueKind.Undefined) return true;
            if (je.ValueKind == JsonValueKind.String) return string.IsNullOrWhiteSpace(je.GetString());
        }
        return false;
    }
}
