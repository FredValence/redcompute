using System.IO;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AntigravityProvider
{
    public bool RequiresIdleForInferenceChanges => true;
    public bool RequiresResidentForInferenceChanges => true;

    public List<ModelInfo> GetAvailableModels() => _catalogs.Values.SelectMany(catalog => catalog).DistinctBy(model => model.Id)
        .Select(model => new ModelInfo { Id = model.Id, Name = model.Name }).ToList();

    public Task<SessionInferenceOptions> GetInferenceOptionsAsync(string sessionId, CancellationToken ct)
    {
        _sessions.TryGetValue(sessionId, out var session);
        var saved = session?.Saved ?? _store.Get(sessionId);
        return Task.FromResult(new SessionInferenceOptions(saved?.Info.Model, saved?.Info.Effort,
            session?.Options.Models ?? (saved is null ? [] : _catalogs.GetValueOrDefault(saved.AuthMode) ?? []))
        {
            CredentialLabel = CredentialLabel(saved?.AuthMode),
        });
    }

    public async Task<bool> TrySetInferenceSettingsAsync(string sessionId, string? model, string? effort, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return false;
        await session.Gate.WaitAsync(ct);
        try
        {
            var info = session.Saved.Info;
            if (info.Status != SessionStatus.Idle) return false;
            var oldModel = info.Model;
            var oldEffort = info.Effort;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                if (await SelectModelAsync(session, model ?? oldModel, effort, timeout.Token))
                {
                    _store.Save(session.Saved);
                    Updated(info);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                _log("[Antigravity] ACP did not confirm the inference setting.", null);
            }
            // The provider may have changed the model before rejecting the effort. Do not send
            // another turn with unknown settings. A resume reapplies the last confirmed selection.
            info.Model = oldModel;
            info.Effort = oldEffort;
            CloseWithGate(session, "idle_timeout");
            return false;
        }
        finally { session.Gate.Release(); }
    }

    private async Task SetNativeModeAsync(Session session, CancellationToken ct)
    {
        var options = session.Options;
        if (options.Mode is { } mode)
        {
            if (mode.Current != "default") await SetOptionAsync(session, mode, "default", ct);
            if (session.Options.Mode?.Current != "default")
                throw new IOException("Antigravity did not confirm its default access mode.");
            return;
        }
        if (options.LegacyMode is null) throw new IOException("Antigravity omitted its ACP access mode.");
        if (options.LegacyMode != "default")
            await session.Connection.RequestAsync("session/set_mode", new
            {
                sessionId = session.Saved.Info.ProviderSessionId, modeId = "default",
            }, ct);
    }

    private async Task<bool> SelectModelAsync(Session session, string? model, string? effort, CancellationToken ct)
    {
        var options = session.Options;
        if (model is not null && options.Models.All(choice => choice.Id != model)) return false;
        if (options.Model is { } modelConfig && model is not null && modelConfig.Current != model)
        {
            await SetOptionAsync(session, modelConfig, model, ct);
            if (session.Options.Model?.Current != model) return false;
        }
        else if (options.Model is null && model is not null && options.LegacyModel != model)
        {
            await session.Connection.RequestAsync("session/set_model", new
            {
                sessionId = session.Saved.Info.ProviderSessionId, modelId = model,
            }, ct);
            session.Options = options with { LegacyModel = model };
        }

        if (effort is not null)
        {
            if (session.Options.Thought is not { } thought || !thought.Has(effort)) return false;
            if (thought.Current != effort) await SetOptionAsync(session, thought, effort, ct);
            if (session.Options.Thought?.Current != effort) return false;
        }
        var effective = session.Options;
        var info = session.Saved.Info;
        info.Model = effective.Model?.Current ?? effective.LegacyModel;
        info.Effort = effective.Thought?.Current;
        _catalogs[session.Saved.AuthMode] = effective.Models.ToArray();
        return info.Model is not null;
    }

    private async Task SetOptionAsync(Session session, AcpOption option, string value, CancellationToken ct)
    {
        if (!option.Has(value)) throw new IOException("The requested Antigravity ACP configuration value is unavailable.");
        var response = await session.Connection.RequestAsync("session/set_config_option", new
        {
            sessionId = session.Saved.Info.ProviderSessionId, configId = option.Id, value,
        }, ct);
        session.Options = AcpOptions.From(response, session.Options);
    }

    private sealed record AcpOption(string Id, string? Current, IReadOnlyList<(string Id, string Name)> Values)
    {
        internal bool Has(string id) => Values.Any(value => value.Id == id);
    }

    private sealed record AcpOptions
    {
        internal AcpOption? Model { get; init; }
        internal AcpOption? Thought { get; init; }
        internal AcpOption? Mode { get; init; }
        internal string? LegacyMode { get; init; }
        internal string? LegacyModel { get; init; }
        internal IReadOnlyList<(string Id, string Name)> LegacyModels { get; init; } = [];

        internal IReadOnlyList<SessionInferenceModel> Models
        {
            get
            {
                var choices = Model?.Values ?? LegacyModels;
                return choices.Select(choice =>
                {
                    var current = choice.Id == (Model?.Current ?? LegacyModel);
                    // ACP may expose thought levels only for the currently selected model.
                    var efforts = current && Thought is not null
                        ? Thought.Values.Select(value => value.Id).ToArray()
                        : LegacyModels.Select(value => value.Id)
                            .Where(id => id.StartsWith(choice.Id + "-", StringComparison.Ordinal))
                            .Select(id => id[(choice.Id.Length + 1)..])
                            .Where(id => id is "low" or "medium" or "high" or "xhigh" or "max")
                            .Distinct(StringComparer.Ordinal).ToArray();
                    return new SessionInferenceModel(choice.Id, choice.Name, current ? Thought?.Current : null, efforts);
                }).ToArray();
            }
        }

        internal static AcpOptions From(JsonElement payload, AcpOptions? existing = null)
        {
            var result = existing ?? new AcpOptions();
            foreach (var config in payload.Items("configOptions"))
            {
                if (config.Text("id") is not { } id) continue;
                var option = new AcpOption(id, config.Text("currentValue"), Values(config.Items("options")).ToArray());
                result = (config.Text("category") ?? id) switch
                {
                    "model" => result with { Model = option },
                    "thought_level" => result with { Thought = option },
                    "mode" => result with { Mode = option },
                    _ => result,
                };
            }
            if (payload.Field("modes") is { ValueKind: JsonValueKind.Object } modes)
                result = result with { LegacyMode = modes.Text("currentModeId") };
            if (payload.Field("models") is { ValueKind: JsonValueKind.Object } models)
                result = result with
                {
                    LegacyModel = models.Text("currentModelId"),
                    LegacyModels = models.Items("availableModels")
                        .Where(model => model.Text("modelId") is not null)
                        .Select(model => (model.Text("modelId")!, model.Text("name") ?? model.Text("modelId")!)).ToArray(),
                };
            return result;
        }

        private static IEnumerable<(string Id, string Name)> Values(IEnumerable<JsonElement> values)
        {
            foreach (var value in values)
            {
                if (value.Text("value") is { } id) yield return (id, value.Text("name") ?? id);
                foreach (var nested in Values(value.Items("options"))) yield return nested;
            }
        }
    }
}
