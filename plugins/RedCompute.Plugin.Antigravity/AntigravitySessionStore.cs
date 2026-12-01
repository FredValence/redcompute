using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Antigravity;

internal sealed class AntigravitySessionStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;

    private readonly AntigravitySessionStore? _legacyPersonal;

    internal AntigravitySessionStore(string path, AntigravitySessionStore? legacyPersonal = null)
    {
        _legacyPersonal = legacyPersonal;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS GoogleSignIn (
                Slot INTEGER PRIMARY KEY CHECK (Slot = 1), UserId TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Sessions (
                Id TEXT PRIMARY KEY, Started TEXT NOT NULL, Job TEXT NOT NULL UNIQUE, Data TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Messages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, SessionId TEXT NOT NULL, Part TEXT NOT NULL, Data TEXT NOT NULL,
                UNIQUE (SessionId, Part), FOREIGN KEY (SessionId) REFERENCES Sessions (Id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    internal string? GetGoogleOwner()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT UserId FROM GoogleSignIn WHERE Slot=1";
        return cmd.ExecuteScalar() as string;
    }

    internal void BindGoogleOwner(string userId)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO GoogleSignIn (Slot, UserId) VALUES (1, $user) ON CONFLICT (Slot) DO NOTHING";
        cmd.Parameters.AddWithValue("$user", userId);
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT UserId FROM GoogleSignIn WHERE Slot=1";
        if (!string.Equals(cmd.ExecuteScalar() as string, userId, StringComparison.Ordinal))
            throw new InvalidOperationException("This Antigravity sign-in already belongs to another Leaf account.");
        tx.Commit();
    }

    internal SavedSession? Get(string id) => Read("WHERE Id=$value", id).SingleOrDefault()
        ?? _legacyPersonal?.Get(id);
    internal SavedSession? Get(Guid job) => Read("WHERE Job=$value", job.ToString()).SingleOrDefault()
        ?? _legacyPersonal?.Get(job);
    internal List<SavedSession> List()
    {
        var sessions = Read("ORDER BY Started DESC");
        if (_legacyPersonal is null) return sessions;
        return sessions.Concat(_legacyPersonal.List()).OrderByDescending(saved => saved.Info.StartedAt).ToList();
    }

    private List<SavedSession> Read(string clause, string? value = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT Data FROM Sessions {clause}";
        if (value is not null) cmd.Parameters.AddWithValue("$value", value);
        using var reader = cmd.ExecuteReader();
        var sessions = new List<SavedSession>();
        while (reader.Read())
        {
            var saved = JsonSerializer.Deserialize<SavedSession>(reader.GetString(0), Json)!;
            saved.Info.NativeDeveloperInstructions = saved.DeveloperInstructions;
            sessions.Add(saved);
        }
        return sessions;
    }

    internal bool ContainsInput(string sessionId, string uid)
    {
        if (_legacyPersonal?.Get(sessionId) is not null)
            return _legacyPersonal.ContainsInput(sessionId, uid);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM Messages WHERE SessionId=$id AND Part=$part";
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$part", $"user:{uid}");
        return cmd.ExecuteScalar() is not null;
    }

    internal List<UnifiedMessageRecord> History(string id)
    {
        if (_legacyPersonal?.Get(id) is not null)
            return _legacyPersonal.History(id);
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id, Data FROM Messages WHERE SessionId=$id ORDER BY Id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        var messages = new List<UnifiedMessageRecord>();
        while (reader.Read())
        {
            var part = JsonSerializer.Deserialize<AiMessageSnapshot>(reader.GetString(1), Json)!;
            messages.Add(new UnifiedMessageRecord
            {
                Id = reader.GetInt64(0),
                SessionId = id,
                Provider = part.Provider,
                Role = part.Role,
                EventType = part.EventType,
                Content = part.Content,
                MessageId = part.MessageId,
                MessageUid = part.MessageUid,
                ToolName = part.ToolName,
                ToolInput = part.ToolInput,
                ToolResult = part.ToolResult,
                Timestamp = part.Timestamp,
                AttachmentsJson = part.AttachmentsJson,
            });
        }
        return messages;
    }

    internal void Save(SavedSession session, IReadOnlyList<AiMessageSnapshot>? parts = null)
    {
        var info = session.Info;
        if (_legacyPersonal?.Get(info.Id) is not null)
        {
            _legacyPersonal.Save(session, parts);
            return;
        }
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Sessions (Id, Started, Job, Data) VALUES ($id, $started, $job, $data)
            ON CONFLICT (Id) DO UPDATE SET Data=excluded.Data
            """;
        cmd.Parameters.AddWithValue("$id", info.Id);
        cmd.Parameters.AddWithValue("$started", info.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$job", info.JobId!.Value.ToString());
        cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(session, Json));
        cmd.ExecuteNonQuery();

        foreach (var part in parts ?? [])
        {
            using var add = db.CreateCommand();
            add.Transaction = tx;
            add.CommandText = """
                INSERT INTO Messages (SessionId, Part, Data) VALUES ($id, $part, $data)
                ON CONFLICT (SessionId, Part) DO NOTHING
                """;
            add.Parameters.AddWithValue("$id", info.Id);
            add.Parameters.AddWithValue("$part", part.ProviderPartId!);
            add.Parameters.AddWithValue("$data", JsonSerializer.Serialize(part, Json));
            add.ExecuteNonQuery();
        }
        tx.Commit();

        Publish(session, parts);
    }

    internal void Publish(SavedSession session, IReadOnlyList<AiMessageSnapshot>? parts)
    {
        var info = session.Info;
        if (parts is { Count: > 0 } && parts[0].Role != "user")
            SuiteMirror.PublishCompletedMessages(parts);
        SuiteMirror.PublishSession(new AiSessionSnapshot
        {
            Id = info.Id, Provider = info.Provider, ProviderEntity = info.ProviderEntity,
            ProjectPath = info.ProjectPath, ProjectName = info.ProjectName, RepositoryId = info.RepositoryId,
            Placement = info.Placement?.ToJsonString(), NodeId = info.NodeId, StartedAt = info.StartedAt,
            Status = info.Status.ToString(), StopReason = info.StopReason, Model = info.Model, Effort = info.Effort,
            ExternalSessionId = info.ProviderSessionId, JobId = info.JobId, MessageCount = info.MessageCount,
            UserId = info.UserId, Dismissed = info.Dismissed, QualityTier = info.QualityTier, Source = info.Source,
        });
        if (parts is { Count: > 0 } && parts[0].Role == "user")
            SuiteMirror.PublishMessages(parts);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }
}

internal sealed record SavedSession(UnifiedSessionInfo Info, string AuthMode, string? ScratchDirectory,
    int? ProcessId = null, long? ProcessStarted = null, string? PendingUid = null, string? DeveloperInstructions = null, string? PersonalProfile = null);
