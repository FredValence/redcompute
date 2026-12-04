using System.Text.Json;
using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.Codex;

/// <summary>Reads native terminal evidence at the wire boundary. Only the normalized result leaves it.</summary>
internal sealed record CodexTurnFailure(string Message, SessionTurnFailure? Kind)
{
    public static CodexTurnFailure? Read(JsonElement error)
    {
        if (error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (Property(error, "willRetry").ValueKind == JsonValueKind.True) return null;

        var data = Property(error, "data");
        if (Property(data, "willRetry").ValueKind == JsonValueKind.True) return null;
        var message = error.ValueKind == JsonValueKind.String ? error.GetString()
            : Text(error, "message") ?? Text(data, "message");
        var info = Property(error, "codexErrorInfo");
        if (info.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            info = Property(data, "codexErrorInfo");
        var code = Text(data, "code") ?? Text(error, "code");
        var kind = SessionTurnErrors.Classify("codex", message, Structured(info, code, message));
        var legacyKind = SessionTurnErrors.Kind(message);
        if (kind is null && legacyKind == SessionTurnErrors.AuthenticationKind)
            kind = SessionTurnFailure.Authentication;
        return kind switch
        {
            SessionTurnFailure.Reconnect => new("Codex could not refresh the session. Please sign in again.", kind),
            SessionTurnFailure.ReplaceKey => new("The provider rejected the API key.", kind),
            SessionTurnFailure.Transport => new("Codex could not reach the provider.", kind),
            SessionTurnFailure.ProviderUnavailable => new("The provider was temporarily unavailable.", kind),
            SessionTurnFailure.Authentication => new("Codex could not authenticate with the provider.", kind),
            _ => new(SafeMessage(message, SessionTurnErrors.Kind(message, kind)), kind),
        };
    }

    private static string SafeMessage(string? message, string? legacyKind)
    {
        if (message?.Contains('{') != true && message?.TrimStart().StartsWith('[') != true)
            return SessionTurnErrors.Clip(message) ?? "Codex reported an error.";
        return legacyKind switch
        {
            SessionTurnErrors.UsageLimitKind => "The provider reported a usage limit.",
            SessionTurnErrors.TransientKind => "The provider was temporarily unavailable.",
            _ => "Codex reported an error.",
        };
    }

    private static SessionTurnFailure? Structured(JsonElement info, string? code, string? message)
    {
        // A typed refusal or limit remains authoritative even when an error envelope also
        // carries a credential code or text that resembles a refresh error.
        var nativeKind = info.ValueKind == JsonValueKind.String ? info.GetString() : null;
        switch (nativeKind)
        {
            case "usageLimitExceeded" or "sessionBudgetExceeded" or "apiKeySpendLimitExceeded"
                or "projectSpendLimitExceeded" or "organizationSpendLimitExceeded":
                return SessionTurnFailure.UsageLimit;
            case "badRequest" or "contextWindowExceeded" or "modelNotFound" or "rateLimitExceeded"
                or "sandboxError" or "threadRollbackFailed" or "tooManyDenials" or "inferenceHookDenied" or "flexUnavailable"
                or "cyberPolicy" or "bioPolicy" or "misalignmentPolicyViolation":
                return SessionTurnFailure.Other;
            case "serverOverloaded" or "internalServerError" or "policyCapacityUnavailable":
                return SessionTurnErrors.IsTransient(message)
                    ? SessionTurnFailure.ProviderUnavailable : SessionTurnFailure.Other;
        }
        if (Property(info, "activeTurnNotSteerable").ValueKind == JsonValueKind.Object)
            return SessionTurnFailure.Other;
        if (code is "refresh_token_revoked" or "refresh_token_expired" or "refresh_token_reused"
            or "refresh_token_invalidated") return SessionTurnFailure.Reconnect;
        if (code == "invalid_api_key") return SessionTurnFailure.ReplaceKey;
        if (nativeKind == "unauthorized") return SessionTurnFailure.Authentication;
        if (info.ValueKind != JsonValueKind.Object) return null;

        foreach (var transport in new[] { "httpConnectionFailed", "responseStreamConnectionFailed", "responseStreamDisconnected" })
        {
            var details = Property(info, transport);
            if (details.ValueKind != JsonValueKind.Object) continue;
            var status = Property(details, "httpStatusCode");
            if (status.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return SessionTurnFailure.Transport;
            if (status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var number))
                return number switch
                {
                    401 or 403 => SessionTurnFailure.Authentication,
                    408 or 500 or 502 or 503 or 504 or 529 => SessionTurnFailure.Transport,
                    >= 400 and < 500 => SessionTurnFailure.Other,
                    _ => null,
                };
        }
        return null;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
}
