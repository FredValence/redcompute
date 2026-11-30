using System.Text;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

/// <summary>Projects ACP's ordered chunks and native tool IDs into one durable turn.</summary>
internal sealed class AntigravityTurn(string sessionId, string uid, bool unattended)
{
    private readonly List<Part> _parts = [];
    private readonly Dictionary<string, Part> _tools = new(StringComparer.Ordinal);
    private Part? _chunk;

    internal string Uid { get; } = uid;
    internal bool Unattended { get; } = unattended;

    internal UnifiedStreamEvent? Apply(JsonElement update)
    {
        switch (update.Text("sessionUpdate"))
        {
            case "agent_message_chunk":
                return AppendChunk("text", update.Field("content").Text("text"));
            case "agent_thought_chunk":
                return AppendChunk("thinking", update.Field("content").Text("text"));
            case "tool_call":
            case "tool_call_update":
                return ApplyTool(update);
            default:
                return null;
        }
    }

    private UnifiedStreamEvent? AppendChunk(string type, string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        if (_chunk?.Type != type)
        {
            _chunk = new Part(type, $"{Uid}:part:{_parts.Count}");
            _parts.Add(_chunk);
        }
        _chunk.Text.Append(content);
        return new UnifiedStreamEvent { Type = type, Content = content, IsPartial = true, MessageId = _chunk.Id, MessageUid = Uid };
    }

    private UnifiedStreamEvent? ApplyTool(JsonElement update)
    {
        if (update.Text("toolCallId") is not { Length: > 0 } id) return null;
        _chunk = null;
        if (!_tools.TryGetValue(id, out var tool))
        {
            tool = new Part("tool_use", id);
            _tools.Add(id, tool);
            _parts.Add(tool);
        }

        tool.Name = update.Text("title") ?? tool.Name;
        tool.Input = update.Raw("rawInput") ?? tool.Input;
        var status = update.Text("status");
        if (status is "completed" or "failed")
        {
            if (tool.Completed) return null;
            tool.Completed = true;
            var result = new Part("tool_result", id)
            {
                Name = tool.Name,
                Result = update.Raw("rawOutput") ?? update.Raw("content") ?? status,
            };
            _parts.Add(result);
            return result.ToStream(Uid);
        }
        return tool.ToStream(Uid);
    }

    internal void Fail(string message)
    {
        var error = new Part("error", $"{Uid}:error");
        error.Text.Append(message);
        _parts.Add(error);
    }

    internal List<AiMessageSnapshot> Complete() => _parts.Select(part => new AiMessageSnapshot
    {
        Provider = AntigravityProvider.Id,
        SessionId = sessionId,
        Role = "assistant",
        EventType = part.Type,
        Content = part.Text.Length == 0 ? null : part.Text.ToString(),
        ToolName = part.Name,
        ToolInput = part.Input,
        ToolResult = part.Result,
        MessageId = part.Id,
        ProviderPartId = $"{Uid}:{part.Type}:{part.Id}",
        MessageUid = Uid,
        Timestamp = part.Timestamp,
    }).ToList();

    private sealed class Part(string type, string id)
    {
        internal string Type { get; } = type;
        internal string Id { get; } = id;
        internal StringBuilder Text { get; } = new();
        internal DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
        internal string? Name { get; set; }
        internal string? Input { get; set; }
        internal string? Result { get; set; }
        internal bool Completed { get; set; }

        internal UnifiedStreamEvent ToStream(string uid) => new()
        {
            Type = Type, ToolName = Name, ToolInput = Input is null ? null : JsonSerializer.Deserialize<JsonElement>(Input),
            ToolResult = Result, MessageId = Id, MessageUid = uid,
        };
    }
}
