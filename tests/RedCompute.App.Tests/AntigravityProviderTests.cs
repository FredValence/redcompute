using System.IO;
using System.Text.Json.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Antigravity;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class AntigravityProviderTests
{
    private const string Model = "gemini-4-neon";
    private const string Owner = "leaf-owner";
    private const string FakeKey = "test-only-google-key";
    private const string Native = "native-antigravity-session";

    [Fact]
    public async Task Api_profile_streams_and_checkpoints_then_resumes_the_same_native_thread()
    {
        using var fixture = new ProbeHarness("antigravity-api");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        var jobs = new JobTracker();
        var storage = Path.Combine(fixture.Root, "state");
        string id;
        Guid job;
        await using (var provider = Create(config, jobs, storage))
        {
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streams = new List<UnifiedStreamEvent>();
            provider.SessionStreamEvent += (_, item) =>
            {
                streams.Add(item);
                if (item.Type == "status" && item.Content == "idle") reply.TrySetResult();
            };
            var started = await Start(provider, fixture.Root, Provenance(), instructions: "Native instructions for this test.");
            Assert.NotNull(started);
            Assert.Equal(Native, started.ProviderSessionId);
            id = started.Id;
            job = started.JobId!.Value;
            Assert.Equal(Model, started.Model);
            Assert.Equal("high", started.Effort);
            Assert.Contains(provider.GetAvailableModels(), item => item.Id == "gemini-4-carbon");

            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(id, [SessionInputPart.TextPart("wire prompt")], null, "turn-1", "display prompt")).Status);
            await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(id, [SessionInputPart.TextPart("wire prompt")], null, "turn-1")).Status);
            var history = provider.GetSession(id).History;
            Assert.Equal(new[] { "text", "thinking", "tool_use", "tool_result", "text" }, history.Select(item => item.EventType));
            Assert.All(history, item => Assert.Equal("turn-1", item.MessageUid));
            Assert.Equal("display prompt", history[0].Content);
            Assert.Equal("finished", history[^1].Content);
            Assert.Equal("tool-1", history[2].MessageId);
            Assert.Equal("tool-1", history[3].MessageId);
            Assert.Contains(streams, item => item.IsPartial && item.MessageId == history[^1].MessageId);
            await provider.ForceKillAsync(id, SessionStopReasons.MaintenanceRestart);
            Assert.Equal(SessionStopReasons.MaintenanceRestart, provider.GetSessionInfo(id)!.StopReason);
            Assert.Null(jobs.Completed);
        }

        await using var reopened = Create(config, jobs, storage);
        var resumed = await reopened.ResumeSessionAsync(id, Provenance());
        Assert.NotNull(resumed);
        Assert.Equal(job, resumed.JobId);
        Assert.Equal(Native, resumed.ProviderSessionId);
        Assert.Equal(5, reopened.GetSession(id).History.Count);
        Assert.Single(jobs.Created);
        await reopened.StopSessionAsync(id);
        Assert.Equal(job, jobs.Completed);
        Assert.Null(await reopened.ResumeSessionAsync(id, Provenance()));
    }

    [Fact]
    public async Task Personal_profile_requires_a_direct_owner_at_start_and_every_turn()
    {
        using var fixture = new ProbeHarness("antigravity-personal");
        var jobs = new JobTracker();
        await using var provider = Create(Configure(fixture, AntigravityProvider.Personal, Replied()), jobs,
            Path.Combine(fixture.Root, "state"));
        Assert.Null(await Start(provider, fixture.Root, Provenance()));
        Assert.Equal("person_required", provider.LastStartErrorCode);
        var direct = SessionPersonInput.Stamp(Provenance(), true);
        var ready = await Start(provider, fixture.Root, direct);
        Assert.NotNull(ready);
        Assert.False(provider.AllowsInput(ready.Id, direct with { Cause = JobCauses.Agent }));
        Assert.False(provider.AllowsInput(ready.Id, SessionPersonInput.Stamp(direct, false)));
        Assert.False(provider.AllowsInput(ready.Id, direct with { OnBehalfOf = new JobBeneficiary("user", "someone-else") }));
        Assert.Equal(SessionInputDeliveryStatus.Rejected,
            (await provider.TrySendInputAsync(ready.Id, [SessionInputPart.TextPart("automation")], messageUid: "denied")).Status);
        Assert.Empty(provider.GetSession(ready.Id).History);
        using (SessionPersonInput.Push(direct))
            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(ready.Id, [SessionInputPart.TextPart("hello")], messageUid: "direct")).Status);
    }

    [Fact]
    public async Task Invalid_vault_origin_cannot_launch_or_fall_back_to_a_personal_account()
    {
        using var fixture = new ProbeHarness("antigravity-invalid-origin");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        config.KeyBinding = new ProviderKeyBinding(FakeKey, "https://example.com:443");
        await using var provider = Create(config, new JobTracker(), Path.Combine(fixture.Root, "state"));
        Assert.Null(await Start(provider, fixture.Root, Provenance()));
        Assert.Equal("antigravity_auth_required", provider.LastStartErrorCode);
    }

    [Fact]
    public async Task Concurrent_turn_is_busy_and_restart_retains_its_first_input()
    {
        using var fixture = new ProbeHarness("antigravity-busy");
        var script = Replied();
        script["rpc"]!["silent"] = new JsonArray("session/prompt");
        var jobs = new JobTracker();
        var config = Configure(fixture, AntigravityProvider.ApiKey, script);
        var storage = Path.Combine(fixture.Root, "state");
        await using var provider = Create(config, jobs, storage);
        var ready = await Start(provider, fixture.Root, Provenance());
        Assert.NotNull(ready);
        var input = new[] { SessionInputPart.TextPart("first") };
        Assert.Equal(SessionInputDeliveryStatus.Accepted, (await provider.TrySendInputAsync(ready.Id, input, messageUid: "accepted")).Status);
        Assert.Equal(SessionInputDeliveryStatus.Busy, (await provider.TrySendInputAsync(ready.Id, input, messageUid: "new")).Status);
        Assert.Equal(InterruptResult.Interrupted, provider.InterruptSession(ready.Id));
        await provider.ForceKillAsync(ready.Id, SessionStopReasons.MaintenanceRestart);
        var history = provider.GetSession(ready.Id).History;
        Assert.Equal(new[] { "text", "error" }, history.Select(item => item.EventType));
        Assert.All(history, item => Assert.Equal("accepted", item.MessageUid));
    }

    private static ProviderConfig Configure(ProbeHarness fixture, string mode, JsonObject script) => new()
    {
        Type = AntigravityProvider.ProviderTypeName,
        RuntimeBinding = "dedicated",
        KeyBinding = mode == AntigravityProvider.ApiKey ? new ProviderKeyBinding(FakeKey, "https://generativelanguage.googleapis.com:443") : null,
        Extra = new()
        {
            ["auth_mode"] = mode,
            ["owner_user_id"] = Owner,
            ["cli_path"] = fixture.Install("agy", script),
        },
    };

    private static AntigravityProvider Create(ProviderConfig config, JobTracker jobs, string storage)
        => new(config, "ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, storage);

    private static Task<UnifiedSessionInfo?> Start(AntigravityProvider provider, string cwd, JobProvenance provenance, string? instructions = null)
        => provider.StartSessionAsync(cwd, Model, Owner, null, null, "high", null, null,
            null, null, null, null, provenance, null, false, instructions);

    private static JobProvenance Provenance()
        => JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", Owner), null, null);

    private static JsonObject Replied() => JsonNode.Parse("""
        {
          "hold": false,
          "rpc": {
            "results": {
              "initialize": {
                "protocolVersion": 1,
                "agentCapabilities": {
                  "sessionCapabilities": { "resume": {} },
                  "_meta": { "antigravity": { "systemPrompt": { "append": true } } }
                },
                "authMethods": [{ "id": "oauth-personal" }, { "id": "gemini-api-key" }, { "id": "agent-platform" }]
              },
              "authenticate": {},
              "session/new": {
                "sessionId": "native-antigravity-session",
                "configOptions": [
                  { "id": "model", "category": "model", "currentValue": "gemini-4-neon", "options": [
                    { "value": "gemini-4-neon", "name": "Gemini 4 Neon" },
                    { "value": "gemini-4-carbon", "name": "Gemini 4 Carbon" }
                  ]},
                  { "id": "thought_level", "category": "thought_level", "currentValue": "high", "options": [{ "value": "high" }] },
                  { "id": "mode", "category": "mode", "currentValue": "default", "options": [{ "value": "default" }] }
                ]
              },
              "session/prompt": { "stopReason": "end_turn" }
            },
            "beforeResults": {
              "session/prompt": [
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_thought_chunk", "content": { "type": "text", "text": "thinking" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "tool_call", "toolCallId": "tool-1", "title": "Read", "rawInput": { "path": "app.cs" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "tool_call_update", "toolCallId": "tool-1", "status": "completed", "rawOutput": "tool text" } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_message_chunk", "content": { "type": "text", "text": "fin" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_message_chunk", "content": { "type": "text", "text": "ished" } } } }
              ]
            }
          }
        }
        """)!.AsObject().WithResume();

    private sealed class JobTracker : IJobTracker
    {
        internal List<JobRecord> Created { get; } = [];
        internal Guid? Completed { get; private set; }
        public JobRecord CreateJob(JobSubmission submission)
        {
            var job = new JobRecord { Id = Guid.NewGuid(), CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName, InputJson = submission.InputJson };
            Created.Add(job);
            return job;
        }

        public void MarkRunning(Guid jobId) { }
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) => Completed = jobId;
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null) { }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }
}

internal static class AntigravityFixtureExtensions
{
    internal static JsonObject WithResume(this JsonObject script)
    {
        var results = script["rpc"]!["results"]!;
        results["session/resume"] = results["session/new"]!.DeepClone();
        return script;
    }
}
