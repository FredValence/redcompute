using System.IO;
using System.Security.Cryptography;
using System.Text;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AntigravityProvider
{
    private bool HasKey() => !string.IsNullOrWhiteSpace(ProviderKeyBindings.Release(_config, GeminiEndpoint));

    private static string ProfileFor(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    private string OwnerMarker => Path.Combine(_storage, _profile, "google-owner");

    private bool IsUnified => Setting("credential_routing") == "unified";

    private string ConnectionMode => Setting("connection") ?? (IsUnified ? Automatic : Setting("auth_mode")) ?? Automatic;

    private string? LegacyOwner => Setting(_isLegacyPersonal ? "owner_user_id" : "legacy_google_owner");

    private string? GoogleOwner => File.Exists(OwnerMarker) ? File.ReadAllText(OwnerMarker) : LegacyOwner;

    private static string PersonalProfileFor(string userId) => "google-" + ProfileFor(userId);

    private string? GetGoogleProfile(string userId)
    {
        if (File.Exists(OwnerMarker))
            return GoogleOwner == userId ? PersonalProfileFor(userId) : null;
        return LegacyOwner == userId ? LegacyPersonalEntity : null;
    }

    private void RecordGoogleOwner(string userId)
    {
        if (GoogleOwner == userId && File.Exists(OwnerMarker))
            return;

        var pending = OwnerMarker + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(pending, userId);
            File.Move(pending, OwnerMarker, overwrite: false);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static bool CanUseGoogle(JobProvenance provenance, string? userId, bool unattended,
        bool confidential, string? instructions)
        => !unattended && !confidential && string.IsNullOrWhiteSpace(instructions)
            && provenance.Actor.Kind is not ("agent" or "automation")
            && SessionPersonInput.IsDirect(provenance, userId);

    private bool AllowsPersonalInput(SavedSession saved, JobProvenance provenance)
    {
        var info = saved.Info;
        var expectedProfile = info.UserId is { } userId ? GetGoogleProfile(userId) : null;
        var sessionProfile = saved.PersonalProfile ?? LegacyPersonalEntity;
        return expectedProfile == sessionProfile
            && CanUseGoogle(provenance, info.UserId, info.Unattended, info.Confidential, saved.DeveloperInstructions);
    }

    internal static string? SelectCredential(string connection, bool eligibleForGoogle, bool signedIn, bool hasApiKey)
        => connection switch
        {
            Cloud when eligibleForGoogle || !hasApiKey => Cloud,
            ApiKey => hasApiKey ? ApiKey : null,
            Personal when eligibleForGoogle => Personal,
            Automatic when eligibleForGoogle && signedIn => Personal,
            _ when hasApiKey => ApiKey,
            Automatic when eligibleForGoogle => Personal,
            _ => null,
        };

    private string NativeProfile(SavedSession saved)
    {
        if (saved.AuthMode != Personal)
            return Path.Combine(_storage, _profile, saved.AuthMode);

        return saved.PersonalProfile is null or LegacyPersonalEntity
            ? Path.Combine(_storage, ProfileFor(LegacyPersonalEntity), Personal)
            : Path.Combine(_storage, _profile, PersonalProfileFor(saved.Info.UserId!), Personal);
    }

    internal static string? CredentialLabel(string? authMode) => authMode switch
    {
        Personal => "Google sign-in",
        ApiKey => "Gemini API key",
        Cloud => "Google Cloud",
        _ => null,
    };
}
