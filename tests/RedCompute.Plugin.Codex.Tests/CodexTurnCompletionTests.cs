using System.Text.Json;
using System.Reflection;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

public sealed class CodexTurnCompletionTests
{
    [Fact]
    public void TurnStartRequestsAutoReasoningSummary()
    {
        var service = new CodexInteractiveService(new CodexConfig(), new RecordingStore(), null!, null!, null!, null!, null!, () => null, (_, _) => { });
        var info = new CodexSessionInfo { Id = "session-1", ProjectName = "Test", ProjectPath = ".", ThreadId = "thread-1" };

        var value = JsonSerializer.SerializeToElement(service.BuildTurnStartParams(info, []));

        Assert.Equal("auto", value.GetProperty("summary").GetString());
    }

    [Fact]
    public void Updated_effort_is_used_by_the_next_turn_and_survives_loading_the_same_thread()
    {
        var harness = new NotificationHarness();
        harness.Info.ThreadId = "thread-1";
        harness.Info.Model = "test-model";
        harness.Info.Effort = "low";
        harness.Start("turn-1");

        var inFlight = harness.TurnParameters();
        Assert.True(harness.SetInferenceSettings("test-model", "high"));
        Assert.Equal("low", inFlight.GetProperty("effort").GetString());

        var next = harness.TurnParameters();
        Assert.Equal("high", next.GetProperty("effort").GetString());
        Assert.Equal("thread-1", next.GetProperty("threadId").GetString());
        Assert.Equal("test-model", next.GetProperty("model").GetString());

        var reopened = new CodexInteractiveService(new CodexConfig(), harness.Store,
            null!, null!, null!, null!, null!, () => null, (_, _) => { });
        var record = Assert.IsType<CodexSessionInfo>(reopened.GetSessionInfo("session-1"));
        Assert.Equal("high", record.Effort);
        Assert.Equal("thread-1", record.ThreadId);
        Assert.Equal("test-model", record.Model);
        Assert.True(harness.SetInferenceSettings("second-model", "medium"));
        Assert.Equal("test-model", inFlight.GetProperty("model").GetString());
        var afterChange = harness.TurnParameters();
        Assert.Equal("thread-1", afterChange.GetProperty("threadId").GetString());
        Assert.Equal("second-model", afterChange.GetProperty("model").GetString());
        Assert.Equal("medium", afterChange.GetProperty("effort").GetString());
    }

    [Theory]
    // Below Full the sandbox is what Ask means: project writes, no network, never unsandboxed.
    [InlineData("danger-full-access", "ask", "workspaceWrite", false)]
    [InlineData("danger-full-access", null, "workspaceWrite", false)]
    [InlineData("workspace-write", "ask", "workspaceWrite", false)]
    [InlineData("workspace-write", "auto", "workspaceWrite", true)]
    [InlineData("danger-full-access", "auto", "workspaceWrite", true)]
    [InlineData("danger-full-access", "full", "dangerFullAccess", null)]
    [InlineData("workspace-write", "full", "workspaceWrite", true)]
    [InlineData("read-only", "full", "readOnly", false)]
    public void TheTurnSandboxFollowsTheAccessLevel(string configured, string? level, string type, bool? network)
    {
        var service = new CodexInteractiveService(new CodexConfig { SandboxMode = configured }, new RecordingStore(),
            null!, null!, null!, null!, null!, () => null, (_, _) => { });
        var info = new CodexSessionInfo
        {
            Id = "session-1", ProjectName = "Test", ProjectPath = ".", ThreadId = "thread-1", AccessLevel = level,
            ScratchDirectory = @"S:\Nova\d1", WritableScratchDirectory = @"C:\Scratch\Nova\d1",
        };

        var turn = JsonSerializer.SerializeToElement(service.BuildTurnStartParams(info, []));
        var policy = turn.GetProperty("sandboxPolicy");

        Assert.Equal("on-request", turn.GetProperty("approvalPolicy").GetString());
        Assert.Equal(type, policy.GetProperty("type").GetString());
        Assert.Equal(network, policy.TryGetProperty("networkAccess", out var value) ? value.GetBoolean() : null);
        if (type == "workspaceWrite")
        {
            var roots = policy.GetProperty("writableRoots").Deserialize<string[]>();
            Assert.Equal(OperatingSystem.IsWindows() ? [".", info.WritableScratchDirectory] : ["."], roots);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(policy.GetProperty("excludeTmpdirEnvVar").GetBoolean());
                Assert.True(policy.GetProperty("excludeSlashTmp").GetBoolean());
            }
        }
        else
        {
            Assert.False(policy.TryGetProperty("writableRoots", out _));
        }
    }

    [Fact]
    public void A_scratch_environment_path_alone_does_not_grant_writes()
    {
        var service = new CodexInteractiveService(new CodexConfig(), new RecordingStore(),
            null!, null!, null!, null!, null!, () => null, (_, _) => { });
        var info = new CodexSessionInfo
        {
            Id = "session-1", ProjectName = "Test", ProjectPath = ".", ThreadId = "thread-1",
            ScratchDirectory = @"S:\Nova\d1",
        };

        var policy = JsonSerializer.SerializeToElement(service.BuildSandboxPolicy(info));

        Assert.Equal(new[] { "." }, policy.GetProperty("writableRoots").Deserialize<string[]>());
    }

    [Theory]
    [InlineData("redcompute/0.170.0 (Windows 10.0.26200; x86_64) dumb (redcompute; 0.2.0)", true)]
    [InlineData("redcompute/0.171.0", true)]
    [InlineData("redcompute/0.169.0", false)]
    [InlineData("redcompute/0.170.0-alpha.1", false)]
    [InlineData(null, false)]
    public void Only_a_supported_app_server_gets_the_additional_windows_root(string? userAgent, bool supported)
        => Assert.Equal(supported, CodexInteractiveService.SupportsPhysicalScratchWriteRoot(
            JsonSerializer.SerializeToElement(new { userAgent })));

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n")]
    public void ExplicitSilentFinalSnapshotCompletesWithoutDisplayText(string text)
    {
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            turn = new { status = "completed", items = new[] { new { type = "agentMessage", phase = "final_answer", text } } }
        }));
        Assert.Null(CodexInteractiveService.TurnCompletionError(payload.RootElement, false, false));
        Assert.Null(CodexInteractiveService.CompletionFinalOutput(payload.RootElement));
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("turn/completed", new
        {
            turn = new { status = "completed", items = new[] { new { type = "agentMessage", phase = "final_answer", text } } }
        });
        Assert.Equal("completed", Assert.Single(harness.Events).Content);
        Assert.DoesNotContain(harness.Store.Messages, m => m.EventType is "text" or "error");
    }

    [Fact]
    public void LateItemsFromInterruptedTurnNeverReachTheStreamOrTranscript()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1", "input-1");
        harness.AssistantItem("turn-1", "committed", "Committed commentary", "commentary");
        harness.SetInterrupt();
        harness.Complete("interrupted", turnId: "turn-1");
        harness.AssistantItem("turn-1", "late-idle", "Stale while idle");

        harness.Start("turn-2", "input-2");
        harness.AssistantItem("turn-2", "reply-2", "Second reply");
        harness.Complete(turnId: "turn-2");

        harness.Start("turn-3", "input-3");
        harness.AssistantItem("turn-1", "late-active", "Stale during later turn");
        harness.Notify("turn/completed", new
        {
            turn = new
            {
                id = "turn-3", status = "completed",
                items = new[] { new { type = "agentMessage", phase = "final_answer", text = "Third reply" } },
            },
        });

        Assert.Equal("turn-1", harness.Store.UserTurns["input-1"]);
        Assert.Equal("turn-2", harness.Store.UserTurns["input-2"]);
        Assert.Equal("turn-3", harness.Store.UserTurns["input-3"]);
        var expected = new[] { "Committed commentary", "Second reply", "Third reply" };
        Assert.Equal(expected, harness.Store.Messages.Where(m => m.EventType == "text").Select(m => m.Content));
        Assert.Equal(expected, harness.Events.Where(e => e.Type == "text"
            && !string.IsNullOrWhiteSpace(e.Content)).Select(e => e.Content));
        Assert.Contains(harness.Events, e => e.Type == "status" && e.Content == "interrupted");
        Assert.Equal(SessionTurnOutcomes.Completed, harness.Info.LastTurnOutcome);
    }

    [Fact]
    public void NewTurnStartDoesNotInheritUnsettledSilentFinalEvidence()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", "");
        harness.Start("turn-2");
        harness.Complete();
        Assert.Equal("error", Assert.Single(harness.Events).Type);
    }

    [Theory]
    [InlineData("agentMessage", "commentary")]
    [InlineData("agentMessage", null)]
    [InlineData("plan", "final_answer")]
    [InlineData("commandExecution", "final_answer")]
    public void EmptyNonFinalSnapshotStillFails(string type, string? phase)
    {
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            turn = new { status = "completed", items = new[] { new { type, phase, text = "" } } }
        }));
        Assert.Equal("Codex turn completed without final output",
            CodexInteractiveService.TurnCompletionError(payload.RootElement, false, false));
    }

    [Fact]
    public void ExplicitPhaseWithoutTextIsNotSilentFinalEvidence()
    {
        using var payload = JsonDocument.Parse("""{"turn":{"status":"completed","items":[{"type":"agentMessage","phase":"final_answer"}]}}""");
        Assert.Equal("Codex turn completed without final output",
            CodexInteractiveService.TurnCompletionError(payload.RootElement, false, false));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n")]
    public void CompletedSilentFinalNotificationSurvivesEmptySnapshotAndResets(string text)
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", text);
        harness.Complete();
        Assert.DoesNotContain(harness.Store.Messages, m => m.EventType is "error" or "text");
        Assert.Equal("completed", Assert.Single(harness.Events).Content);

        harness.Start("turn-2");
        harness.Complete();
        Assert.Equal("Codex turn completed without final output", harness.Events.Last().Content);
    }

    [Theory]
    [InlineData("item/started", "agentMessage", "final_answer", "")]
    [InlineData("item/started", "agentMessage", "final_answer", "Not completed yet")]
    [InlineData("item/completed", "agentMessage", "commentary", "")]
    [InlineData("item/completed", "agentMessage", "commentary", "Working")]
    [InlineData("item/completed", "plan", "final_answer", "Plan")]
    [InlineData("item/completed", "commandExecution", "final_answer", "")]
    public void NonFinalNotificationsStillFail(string method, string type, string phase, string text)
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item(method, type, phase, text);
        harness.Complete();
        Assert.Equal("error", harness.Events.Last().Type);
        Assert.Equal("Codex turn completed without final output", harness.Events.Last().Content);
    }

    [Theory]
    [InlineData("failed", "Provider failed")]
    [InlineData("completed", "Provider error")]
    public void SilentFinalDoesNotHideProviderFailure(string status, string error)
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", "");
        harness.Complete(status, error);
        Assert.Equal("error", harness.Events.Last().Type);
        Assert.Equal(error, harness.Events.Last().Content);
    }

    [Fact]
    public void InterruptedSilentFinalKeepsInterruptionSemantics()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", "");
        harness.SetInterrupt();
        harness.Complete("failed", "Interrupted");
        // Not an error, and not a completion either: the turn we asked to stop was interrupted.
        Assert.Equal("status", harness.Events.Last().Type);
        Assert.Equal("interrupted", harness.Events.Last().Content);
        Assert.Equal(SessionTurnOutcomes.Interrupted, harness.Info.LastTurnOutcome);
        Assert.NotNull(harness.Info.LastTurnEndedAt);
    }

    [Theory]
    [InlineData("interrupted", true, "interrupted", SessionTurnOutcomes.Interrupted)]
    [InlineData("completed", false, "completed", SessionTurnOutcomes.Completed)]
    // An interrupt that lost the race to a completing turn interrupted nothing.
    [InlineData("completed", true, "completed", SessionTurnOutcomes.Completed)]
    public void TurnEndReportsItsOutcomeAndLabelsAnInterruptedTurnInterrupted(
        string status, bool interruptRequested, string expectedStatus, string expectedOutcome)
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", "Done.");
        if (interruptRequested) harness.SetInterrupt();
        harness.Complete(status);

        Assert.Equal("status", harness.Events.Last().Type);
        Assert.Equal(expectedStatus, harness.Events.Last().Content);
        Assert.Equal(expectedOutcome, harness.Info.LastTurnOutcome);
    }

    [Fact]
    public void InterruptNobodyHereRequestedStillReportsInterruptedOutcome()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Complete("interrupted");

        // Stopped from another Codex surface: still surfaced as before, but the outcome is the truth.
        Assert.Equal("error", harness.Events.Last().Type);
        Assert.Equal(SessionTurnOutcomes.Interrupted, harness.Info.LastTurnOutcome);
    }

    [Fact]
    public void FailedTurnReportsFailed()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Complete("failed", "model overloaded");

        Assert.Equal("error", harness.Events.Last().Type);
        Assert.Equal(SessionTurnOutcomes.Failed, harness.Info.LastTurnOutcome);
    }

    [Fact]
    public void CleanTurnEndSaysCompletedAndTheNextTurnDoesNotInheritIt()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/completed", "agentMessage", "final_answer", "Done.");
        harness.Complete("completed");
        // Same reason Claude Code gives, so completion callbacks stop reporting "unknown" for Codex.
        Assert.Equal("completed", harness.Info.StopReason);

        harness.Start("turn-2");
        harness.SetInterrupt();
        harness.Complete("interrupted");
        Assert.Null(harness.Info.StopReason);
    }

    [Fact]
    public void NonemptyStreamedFinalStillPersistsOnceAndDoesNotBroadcastTwice()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Item("item/started", "agentMessage", "final_answer", "");
        harness.Notify("item/agentMessage/delta", new { itemId = "item-1", delta = "Done." });
        harness.Item("item/completed", "agentMessage", "final_answer", "Done.");
        harness.Complete();
        Assert.Equal("Done.", Assert.Single(harness.Events.Where(e => e.Type == "text")).Content);
        Assert.Equal("Done.", Assert.Single(harness.Store.Messages.Where(m => m.EventType == "text")).Content);
        Assert.DoesNotContain(harness.Events, e => e.Type == "error");
    }

    [Fact]
    public void EmptyReasoningStartIsVisibleImmediatelyWithoutPersistingAPartial()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("item/started", new { item = new { type = "reasoning", id = "r1", summary = Array.Empty<string>(), content = Array.Empty<string>() } });
        var started = Assert.Single(harness.Events);
        Assert.Equal("thinking", started.Type);
        Assert.Equal("r1", started.MessageId);
        Assert.True(started.IsPartial);
        Assert.Equal("", started.Content);
        Assert.False(string.IsNullOrEmpty(started.MessageUid));
        Assert.Empty(harness.Store.Messages);

        harness.Notify("item/completed", new { item = new { type = "reasoning", id = "r1", summary = new[] { "Completed summary" }, content = Array.Empty<string>() } });
        Assert.Equal("Completed summary", harness.Events.Last().Content);
        Assert.False(harness.Events.Last().IsPartial);
        Assert.Equal(started.MessageUid, harness.Events.Last().MessageUid);
        Assert.Equal("Completed summary", Assert.Single(harness.Store.Messages).Content);
    }

    [Fact]
    public void StreamedReasoningSettlesWithoutEchoAndPersistsTheFullSummaryOnce()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("item/started", new { item = new { type = "reasoning", id = "r1", summary = Array.Empty<string>() } });
        harness.Notify("item/reasoning/summaryTextDelta", new { itemId = "r1", delta = "First" });
        harness.Notify("item/reasoning/summaryPartAdded", new { itemId = "r1", summaryIndex = 1 });
        harness.Notify("item/reasoning/summaryTextDelta", new { itemId = "r1", delta = "Second" });
        harness.Notify("item/completed", new { item = new { type = "reasoning", id = "r1", summary = new[] { "First", "Second" } } });
        Assert.Equal(5, harness.Events.Count);
        Assert.Equal("First\n\nSecond", string.Concat(harness.Events.Select(e => e.Content)));
        Assert.False(harness.Events.Last().IsPartial);
        Assert.Equal("", harness.Events.Last().Content);
        Assert.Equal("First\n\nSecond", Assert.Single(harness.Store.Messages).Content);
        Assert.All(harness.Events, e => Assert.Equal(harness.Events[0].MessageUid, e.MessageUid));
    }

    [Fact]
    public void SummarySeparatorAloneDoesNotSuppressCompletedFallback()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("item/started", new { item = new { type = "reasoning", id = "r1", summary = Array.Empty<string>() } });
        harness.Notify("item/reasoning/summaryPartAdded", new { itemId = "r1", summaryIndex = 1 });
        harness.Notify("item/completed", new { item = new { type = "reasoning", id = "r1", summary = new[] { "Fallback" } } });
        Assert.Equal("Fallback", harness.Events.Last().Content);
        Assert.Equal("Fallback", Assert.Single(harness.Store.Messages).Content);
    }

    [Fact]
    public void ReasoningWithoutPublicSummaryStillSettlesAndDoesNotBecomeFinalOutput()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        foreach (var method in new[] { "item/started", "item/completed" })
            harness.Notify(method, new { item = new { type = "reasoning", id = "r1", summary = Array.Empty<string>() } });
        Assert.Equal(2, harness.Events.Count);
        Assert.True(harness.Events[0].IsPartial);
        Assert.False(harness.Events[1].IsPartial);
        Assert.Equal("", Assert.Single(harness.Store.Messages).Content);
        harness.Complete();
        Assert.Equal("Codex turn completed without final output", harness.Events.Last().Content);
    }

    [Fact]
    public void ContextCompactionPersistsOnePairedActivityInsideTheRunningTurn()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        var item = new { item = new { type = "contextCompaction", id = "compact-1" } };

        harness.Notify("item/started", item);
        harness.Notify("item/completed", item);

        Assert.Collection(harness.Events,
            started =>
            {
                Assert.Equal("tool_use", started.Type);
                Assert.Equal("ContextCompaction", started.ToolName);
            },
            completed =>
            {
                Assert.Equal("tool_result", completed.Type);
                Assert.Equal("Context compacted", completed.ToolResult);
            });
        Assert.False(string.IsNullOrWhiteSpace(harness.Events[0].MessageUid));
        Assert.Equal(harness.Events[0].MessageUid, harness.Events[1].MessageUid);
        Assert.Equal(2, harness.Store.Messages.Count);
        Assert.All(harness.Store.Messages, message =>
            Assert.Equal(harness.Events[0].MessageUid, message.MessageUid));
        Assert.DoesNotContain(harness.Events, e => e.Type == "status");
    }

    [Fact]
    public void Structured_terminal_error_without_a_message_does_not_persist_the_wire_object()
    {
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("turn/completed", new
        {
            turn = new { id = "turn-1", status = "failed", error = new
            {
                codexErrorInfo = new { responseStreamDisconnected = new { httpStatusCode = (int?)null } },
                additionalDetails = "private fixture detail",
            } },
        });
        Assert.Equal("Codex could not reach the provider.", Assert.Single(harness.Events).Content);
        Assert.Equal(SessionTurnFailure.Transport, harness.Info.LastTurnFailure);
    }

    [Fact]
    public void Retrying_error_is_ignored_and_revoked_completion_settles_once()
    {
        const string revoked = "Your access token could not be refreshed because your refresh token was revoked. Please log out and sign in again.";
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("error", new { turnId = "turn-1", message = revoked, willRetry = true });
        Assert.Empty(harness.Events);
        Assert.Null(harness.Info.LastTurnOutcome);

        var completion = new { turn = new { id = "turn-1", status = "failed", error = new { message = revoked } } };
        harness.Notify("turn/completed", completion);
        harness.Notify("turn/completed", completion);
        Assert.Equal("error", Assert.Single(harness.Events).Type);
        Assert.Equal(SessionTurnOutcomes.Failed, harness.Info.LastTurnOutcome);
        Assert.Equal(SessionTurnFailure.Reconnect, harness.Info.LastTurnFailure);
    }

    [Theory]
    [InlineData("refresh_token_revoked", "null", SessionTurnFailure.Reconnect)]
    [InlineData("invalid_api_key", "null", SessionTurnFailure.ReplaceKey)]
    [InlineData(null, """{"httpConnectionFailed":{"httpStatusCode":null}}""", SessionTurnFailure.Transport)]
    [InlineData(null, """{"httpConnectionFailed":{"httpStatusCode":401}}""", SessionTurnFailure.Authentication)]
    [InlineData("refresh_token_revoked", "\"usageLimitExceeded\"", SessionTurnFailure.UsageLimit)]
    [InlineData("invalid_api_key", "\"cyberPolicy\"", SessionTurnFailure.Other)]
    [InlineData("refresh_token_revoked", "\"serverOverloaded\"", SessionTurnFailure.Other)]
    public void Native_terminal_evidence_disambiguates_the_same_refresh_message(
        string? code, string nativeInfo, SessionTurnFailure expected)
    {
        using var info = JsonDocument.Parse(nativeInfo);
        var harness = new NotificationHarness();
        harness.Start("turn-1");
        harness.Notify("turn/completed", new
        {
            turn = new { id = "turn-1", status = "failed", error = new
            {
                message = "Your access token could not be refreshed",
                codexErrorInfo = info.RootElement,
                data = new { code },
            } },
        });
        Assert.Equal(expected, harness.Info.LastTurnFailure);
    }

    [Theory]
    [InlineData("""{"willRetry":true,"data":{"code":"refresh_token_revoked"}}""")]
    [InlineData("""{"data":{"willRetry":true,"code":"refresh_token_revoked"}}""")]
    public void Pending_native_authentication_error_has_no_terminal_classification(string error)
    {
        using var json = JsonDocument.Parse(error);
        Assert.Null(CodexTurnFailure.Read(json.RootElement));
    }

    // Exercise the production notification handler and its actual per-session state without an app-server process.
    private sealed class NotificationHarness
    {
        private readonly CodexInteractiveService _service;
        private readonly object _session;
        private readonly Type _sessionType;
        public RecordingStore Store { get; } = new();
        public List<CodexStreamEvent> Events { get; } = [];
        public NotificationHarness()
        {
            _service = new CodexInteractiveService(new CodexConfig(), Store, null!, null!, null!, null!, null!, () => null, (_, _) => { });
            _service.StreamEvent += (_, e) => Events.Add(e);
            _sessionType = typeof(CodexInteractiveService).GetNestedType("ManagedSession", BindingFlags.NonPublic)!;
            _session = Activator.CreateInstance(_sessionType, nonPublic: true)!;
            _sessionType.GetProperty("Info")!.SetValue(_session, new CodexSessionInfo { Id = "session-1", ProjectName = "Test", ProjectPath = "." });
            var sessions = typeof(CodexInteractiveService).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_service)!;
            sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, ["session-1", _session]);
        }
        public void Notify(string method, object payload)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            typeof(CodexInteractiveService).GetMethod("OnNotification", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_service, ["session-1", method, json.RootElement]);
        }
        public void Start(string id, string? inputUid = null)
        {
            _sessionType.GetProperty("PendingTurnUid")!.SetValue(_session, inputUid);
            Notify("turn/started", new { turn = new { id } });
        }

        public void AssistantItem(string turnId, string id, string text, string phase = "final_answer")
        {
            const string type = "agentMessage";
            Notify("item/started", new { turnId, item = new { id, type, phase, text = "" } });
            Notify("item/agentMessage/delta", new { turnId, itemId = id, delta = text });
            Notify("item/completed", new { turnId, item = new { id, type, phase, text } });
        }

        public void Item(string method, string type, string phase, string text) => Notify(method, new { item = new { id = "item-1", type, phase, text } });
        public void Complete(string status = "completed", string? error = null, string? turnId = null) =>
            Notify("turn/completed", new { turn = new { id = turnId, status, error, items = Array.Empty<object>() } });
        public void SetInterrupt() => _sessionType.GetProperty("InterruptRequested")!.SetValue(_session, true);
        public bool SetInferenceSettings(string? model, string? effort) => _service.TrySetInferenceSettings(Info.Id, model, effort);
        public JsonElement TurnParameters() => JsonSerializer.SerializeToElement(_service.BuildTurnStartParams(Info, []));
        public CodexSessionInfo Info => (CodexSessionInfo)_sessionType.GetProperty("Info")!.GetValue(_session)!;
    }

    private sealed class RecordingStore : ICodexSessionStore
    {
        public List<CodexMessageRecord> Messages { get; } = [];
        public Dictionary<string, string> UserTurns { get; } = [];
        public void SetUserTurnId(string sessionId, string messageUid, string turnId) => UserTurns[messageUid] = turnId;
        public List<CodexSessionRecord> GetActiveSessions() => [];
        public List<CodexSessionRecord> GetSessionsWithStopReason(string status, string stopReason) => [];
        public void SaveSession(CodexSessionRecord record) => _record = record;
        private CodexSessionRecord? _record;
        public CodexSessionRecord? FindSession(string sessionId) => _record?.Id == sessionId ? _record : null;
        public CodexSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<CodexSessionRecord> GetSessionsWithoutJobs() => [];
        public List<CodexSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public void DismissSession(string sessionId) { }
        public void AddMessage(CodexMessageRecord message) => Messages.Add(message);
        public void AddMessages(List<CodexMessageRecord> messages) => Messages.AddRange(messages);
        public List<CodexMessageRecord> GetMessages(string sessionId, int limit = 50_000) => Messages;
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
    }

    [Fact]
    public void CompletedTurnUsesFinalItemAsAuthoritativeFallback()
    {
        using var payload = JsonDocument.Parse(
            """
            {"turn":{"status":"completed","error":null,"items":[
              {"type":"agentMessage","text":"Done.","phase":"final_answer"}
            ]}}
            """);

        Assert.Null(CodexInteractiveService.TurnCompletionError(
            payload.RootElement, hasFinalOutput: false, interruptRequested: false));
        var recovered = Assert.IsType<CodexStreamEvent>(
            CodexInteractiveService.CompletionFinalOutput(payload.RootElement));
        Assert.Equal("Done.", recovered.Content);
        Assert.Equal("final_answer", recovered.Phase);
    }

    [Fact]
    public void OutputlessCompletedTurnBecomesExplicitError()
    {
        using var payload = JsonDocument.Parse(
            """{"turn":{"status":"completed","error":null,"items":[]}}""");

        Assert.Equal(
            "Codex turn completed without final output",
            CodexInteractiveService.TurnCompletionError(
                payload.RootElement, hasFinalOutput: false, interruptRequested: false));
    }

    [Fact]
    public void LegacyNonemptyFinalWithoutPhaseStillUsesSnapshotFallback()
    {
        using var payload = JsonDocument.Parse("""{"turn":{"status":"completed","items":[{"type":"agentMessage","text":"Legacy answer"}]}}""");
        Assert.Null(CodexInteractiveService.TurnCompletionError(payload.RootElement, false, false));
        Assert.Equal("Legacy answer", CodexInteractiveService.CompletionFinalOutput(payload.RootElement)!.Content);
    }

    [Fact]
    public void FailedTurnPreservesProviderError()
    {
        using var payload = JsonDocument.Parse(
            """{"turn":{"status":"failed","error":{"message":"No output in stream"},"items":[]}}""");

        Assert.Equal(
            "No output in stream",
            CodexInteractiveService.TurnCompletionError(
                payload.RootElement, hasFinalOutput: false, interruptRequested: false));
    }

    [Fact]
    public void InterruptedTurnMayEndWithoutFinalOutput()
    {
        using var payload = JsonDocument.Parse(
            """{"turn":{"status":"failed","error":{"message":"Interrupted"},"items":[]}}""");

        Assert.Null(CodexInteractiveService.TurnCompletionError(
            payload.RootElement, hasFinalOutput: false, interruptRequested: true));
    }

    [Fact]
    public void CommentaryDoesNotSatisfyFinalOutputInvariant()
    {
        using var agentMessage = JsonDocument.Parse(
            """{"item":{"type":"agentMessage"}}""");
        Assert.False(CodexInteractiveService.IsFinalOutput(
            "item/completed", agentMessage.RootElement, new CodexStreamEvent
        {
            Type = "text",
            Content = "Working on it",
            Phase = "commentary",
        }));
        Assert.True(CodexInteractiveService.IsFinalOutput(
            "item/completed", agentMessage.RootElement, new CodexStreamEvent
        {
            Type = "text",
            Content = "Finished",
            Phase = "final_answer",
        }));
    }

    [Fact]
    public void PlanTextDoesNotSatisfyFinalOutputInvariant()
    {
        using var plan = JsonDocument.Parse(
            """{"item":{"type":"plan"}}""");

        Assert.False(CodexInteractiveService.IsFinalOutput(
            "item/completed", plan.RootElement, new CodexStreamEvent
            {
                Type = "text",
                Content = "1. Investigate",
            }));
    }
}
