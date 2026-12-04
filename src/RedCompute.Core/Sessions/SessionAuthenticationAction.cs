using System.Text.Json.Serialization;

namespace RedCompute.Core.Sessions;

[JsonConverter(typeof(JsonStringEnumConverter<SessionAuthenticationAction>))]
public enum SessionAuthenticationAction
{
    [JsonStringEnumMemberName("reconnect")]
    Reconnect,
    [JsonStringEnumMemberName("replace_key")]
    ReplaceKey,
}

/// <summary>Provider and node recorded when the failure occurred, before any binding change.</summary>
public sealed record SessionAuthenticationTarget(
    string Provider, string? ProviderEntity, string? NodeId, string? ProviderSessionId);

/// <summary>Normalized terminal evidence from the provider adapter.</summary>
public enum SessionTurnFailure
{
    Authentication,
    Reconnect,
    ReplaceKey,
    Transport,
    ProviderUnavailable,
    UsageLimit,
    Other,
}
