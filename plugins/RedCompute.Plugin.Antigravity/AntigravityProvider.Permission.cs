using System.IO;
using System.Text.Json;
using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.Antigravity;

public sealed partial class AntigravityProvider
{
    private static readonly JsonElement EmptyArray = JsonSerializer.SerializeToElement(Array.Empty<string>());
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new { });
    private static readonly TimeSpan PermissionTimeout = TimeSpan.FromMinutes(30);

    private async Task OnAgentRequestAsync(Session session, string method, JsonElement packet)
    {
        var rpcId = packet.Field("id");
        var parameters = packet.Field("params");
        if (method != "session/request_permission" || parameters.Text("sessionId") != session.Saved.Info.ProviderSessionId)
        {
            await session.Connection.RefuseAsync(rpcId);
            return;
        }

        var tool = parameters.Field("toolCall");
        var raw = tool.Field("rawInput");
        if (raw.ValueKind == JsonValueKind.Undefined) raw = EmptyObject;
        var options = parameters.Items("options").ToArray();
        var allow = Option(options, "allow_once");
        var deny = Option(options, "reject_once");
        var turn = session.Turn;
        if (turn is null || turn.Unattended || session.Saved.Info.Unattended || allow is null)
        {
            await ReplyPermissionAsync(session, rpcId, deny);
            return;
        }

        var requestId = $"permission-{rpcId.GetRawText().Trim('"')}";
        var askedAt = DateTimeOffset.UtcNow;
        var (summary, description) = PermissionSummaries.Of(raw.Text("command") ?? raw.Text("path") ??
            raw.Text("filePath") ?? raw.Text("url"), tool.Text("title"), "Use a tool");
        var request = new PendingPermissionRequest
        {
            ToolName = tool.Text("kind") ?? "tool", ToolUseId = tool.Text("toolCallId"), Input = raw,
            Summary = summary, Description = description, Cwd = session.Saved.Info.ProjectPath,
            Options = [SessionPermissionDecisions.AllowOnce, SessionPermissionDecisions.Deny],
        };
        var question = new PendingSessionQuestion
        {
            RequestId = requestId, Kind = PendingSessionQuestion.PermissionKind, Permission = request,
            ToolName = request.ToolName, ToolUseId = request.ToolUseId, Input = raw, Questions = EmptyArray,
            InputMessageUid = turn.Uid, AskedAt = askedAt, ExpiresAt = askedAt + PermissionTimeout,
        };
        var pending = new Permission(rpcId, question, allow, deny);
        if (!session.Permissions.TryAdd(requestId, pending)) return;
        pending.Expiry = new Timer(_ => _ = SettlePermissionAsync(session, requestId, SessionPermissionDecisions.Deny),
            null, PermissionTimeout, Timeout.InfiniteTimeSpan);
        Emit(session.Saved.Info.Id, new UnifiedStreamEvent
        {
            Type = "question", Kind = question.Kind, RequestId = requestId, Permission = request,
            ToolName = request.ToolName, MessageId = request.ToolUseId, MessageUid = turn.Uid,
        });
        Updated(session.Saved.Info);
    }

    public IReadOnlyList<PendingSessionQuestion> GetPendingQuestions(string sessionId)
        => _sessions.TryGetValue(sessionId, out var session)
            ? session.Permissions.Values.Select(pending => pending.Question).OrderBy(question => question.AskedAt).ToArray() : [];

    public QuestionAnswerResult SubmitQuestionAnswer(string sessionId, SessionQuestionAnswer answer)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return QuestionAnswerResult.SessionNotFound;
        if (answer.Decision is not (SessionPermissionDecisions.AllowOnce or SessionPermissionDecisions.Deny))
            return QuestionAnswerResult.InvalidDecision;
        return SettlePermissionAsync(session, answer.RequestId, answer.Decision).GetAwaiter().GetResult();
    }

    private async Task<QuestionAnswerResult> SettlePermissionAsync(Session session, string requestId, string decision)
    {
        if (!session.Permissions.TryRemove(requestId, out var pending)) return QuestionAnswerResult.RequestNotFound;
        pending.Expiry?.Dispose();
        if (session.Saved.Info.Unattended) decision = SessionPermissionDecisions.Deny;
        try
        {
            await ReplyPermissionAsync(session, pending.RpcId, decision == SessionPermissionDecisions.AllowOnce ? pending.Allow : pending.Deny)
                .WaitAsync(RequestTimeout);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            PublishPermissionResolution(session, pending.Question, null);
            return QuestionAnswerResult.Error;
        }
        PublishPermissionResolution(session, pending.Question, decision);
        return decision == SessionPermissionDecisions.AllowOnce ? QuestionAnswerResult.Allowed : QuestionAnswerResult.Denied;
    }

    private void WithdrawPermissions(Session session, bool reply = false)
    {
        foreach (var requestId in session.Permissions.Keys)
        {
            if (reply)
            {
                _ = SettlePermissionAsync(session, requestId, SessionPermissionDecisions.Deny);
                continue;
            }
            if (!session.Permissions.TryRemove(requestId, out var pending)) continue;
            pending.Expiry?.Dispose();
            PublishPermissionResolution(session, pending.Question, null);
        }
    }

    private void PublishPermissionResolution(Session session, PendingSessionQuestion question, string? decision)
    {
        Emit(session.Saved.Info.Id, new UnifiedStreamEvent
        {
            Type = "question_resolved", Kind = question.Kind, RequestId = question.RequestId, Decision = decision,
            Content = decision, ToolName = question.ToolName, MessageId = question.ToolUseId, MessageUid = question.InputMessageUid,
        });
        Updated(session.Saved.Info);
    }

    private static string? Option(IEnumerable<JsonElement> options, string kind)
        => options.FirstOrDefault(option => option.Text("kind") == kind).Text("optionId");

    private static Task ReplyPermissionAsync(Session session, JsonElement id, string? option)
        => session.Connection.ReplyAsync(id, option is null
            ? new { outcome = new { outcome = "cancelled" } }
            : (object)new { outcome = new { outcome = "selected", optionId = option } });

    private sealed record Permission(JsonElement RpcId, PendingSessionQuestion Question, string Allow, string? Deny)
    {
        internal Timer? Expiry { get; set; }
    }
}
