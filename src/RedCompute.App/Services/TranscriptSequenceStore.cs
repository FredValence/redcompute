using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;

namespace RedCompute.App.Services;

internal readonly record struct TranscriptStamp(string Epoch, long Sequence);
internal readonly record struct RemoteTranscriptBinding(string NodeId, string RuntimeId, long Generation);
internal readonly record struct RemoteTranscriptRecord(long Sequence, string EventId, string PayloadDigest);
internal readonly record struct RemoteTranscriptReservation(TranscriptStamp Stamp, bool Persisted);

/// <summary>
/// What a reader needs to project durable records into the session's current epoch: the epoch, the
/// rotation point a snapshot may claim as covered, and the sequence ranges that were rolled back.
/// A rollback changes the epoch and never the sequence, so sequences stay ordered across epochs.
/// </summary>
internal sealed record TranscriptEpochView(
    string Epoch,
    long RotationSequence,
    IReadOnlyList<(long From, long Through)> RemovedRanges)
{
    public bool IsRemoved(long? sequence) =>
        sequence is { } value && RemovedRanges.Any(range => value >= range.From && value <= range.Through);
}

internal interface ITranscriptSequenceStore
{
    TranscriptStamp Next(string provider, string sessionId);

    /// <summary>Null until the session's first rollback: its epoch is then still the derived one.</summary>
    TranscriptEpochView? CurrentView(string provider, string sessionId) => null;

    /// <summary>
    /// Moves the session to the epoch owned by this rollback, once. Consumes one sequence for the
    /// rotation point and removes [<paramref name="removedFromSequence"/>, that point]. A repeat of
    /// the same rollback id returns the stored stamp and changes nothing.
    /// </summary>
    TranscriptStamp Rotate(string provider, string sessionId, string rollbackId, long? removedFromSequence) =>
        throw new NotSupportedException();
}

/// <summary>
/// Durable allocator for transcript transport order. A session's numbers are reserved
/// <see cref="BlockSize"/> at a time: one flushed SQLite write makes a block durable before any
/// number in it leaves the central transcript pipeline, and the numbers inside the block are then
/// handed out from memory. A restart starts above the reserved ceiling, so it can skip sequence
/// values but can never reuse them.
/// </summary>
/// <remarks>
/// TranscriptCursors.LastSequence is that ceiling, not the last number issued. One allocator per
/// database: a session's order is the order this instance hands numbers out in, which is why the
/// host admits a single RedCompute (<c>HostInstance</c>) and builds a single store.
/// </remarks>
internal sealed partial class TranscriptSequenceStore : ITranscriptSequenceStore
{
    internal const int BlockSize = 64;

    private readonly string _connectionString;
    private readonly object _gate = new();
    // What this process may still issue per session without a write. Under _gate.
    private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);

    /// <summary>A session's line: its epoch, the last number issued, and the durable ceiling.</summary>
    private readonly record struct Line(string Epoch, long Issued, long ReservedThrough);

    public TranscriptSequenceStore(string? databasePath = null, int busyTimeoutSeconds = 5)
    {
        var usePooling = databasePath is null;
        databasePath ??= ComputeStorage.Current.Database;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = usePooling,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();
        EnsureSchema();
    }

    public TranscriptEpochView? CurrentView(string provider, string sessionId)
    {
        lock (_gate)
        {
            var key = $"{provider}\n{sessionId}";
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Epoch, RemovedFromSequence, RotationSequence FROM TranscriptRotations
                WHERE SessionKey = $key ORDER BY RotationSequence
                """;
            command.Parameters.AddWithValue("$key", key);
            using var reader = command.ExecuteReader();
            string? epoch = null;
            long rotation = 0;
            var ranges = new List<(long From, long Through)>();
            while (reader.Read())
            {
                epoch = reader.GetString(0);
                rotation = reader.GetInt64(2);
                if (!reader.IsDBNull(1)) ranges.Add((reader.GetInt64(1), rotation));
            }
            return epoch is null ? null : new TranscriptEpochView(epoch, rotation, ranges);
        }
    }

    public TranscriptStamp Rotate(string provider, string sessionId, string rollbackId, long? removedFromSequence)
    {
        lock (_gate)
        {
            var key = $"{provider}\n{sessionId}";
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using (var existing = connection.CreateCommand())
            {
                existing.Transaction = transaction;
                existing.CommandText = """
                    SELECT Epoch, RotationSequence FROM TranscriptRotations
                    WHERE SessionKey = $key AND RollbackId = $rollback
                    """;
                existing.Parameters.AddWithValue("$key", key);
                existing.Parameters.AddWithValue("$rollback", rollbackId);
                using var reader = existing.ExecuteReader();
                if (reader.Read())
                    return new TranscriptStamp(reader.GetString(0), reader.GetInt64(1));
            }

            var epoch = TranscriptOrdering.RotatedEpoch(provider, sessionId, rollbackId);
            // The sequence is never reset: it orders kept records and new ones in one line.
            var line = Take(connection, transaction, provider, sessionId, key, epoch);
            var sequence = line.Issued;
            using (var record = connection.CreateCommand())
            {
                record.Transaction = transaction;
                record.CommandText = """
                    INSERT INTO TranscriptRotations (SessionKey, RollbackId, Epoch, RemovedFromSequence, RotationSequence)
                    VALUES ($key, $rollback, $epoch, $from, $sequence);
                    """;
                record.Parameters.AddWithValue("$key", key);
                record.Parameters.AddWithValue("$rollback", rollbackId);
                record.Parameters.AddWithValue("$epoch", epoch);
                record.Parameters.AddWithValue("$from", (object?)removedFromSequence ?? DBNull.Value);
                record.Parameters.AddWithValue("$sequence", sequence);
                record.ExecuteNonQuery();
            }
            transaction.Commit();
            _lines[key] = line;
            return new TranscriptStamp(epoch, sequence);
        }
    }

    public TranscriptStamp Next(string provider, string sessionId)
    {
        lock (_gate)
        {
            var key = $"{provider}\n{sessionId}";
            if (!_lines.TryGetValue(key, out var line) || line.Issued == line.ReservedThrough)
            {
                using var connection = Open();
                line = Reserve(connection, null, provider, sessionId, key, rotatedEpoch: null);
            }
            else
            {
                line = line with { Issued = line.Issued + 1 };
            }

            _lines[key] = line;
            return new(line.Epoch, line.Issued);
        }
    }

    /// <summary>
    /// The session's line with its next number issued, taken inside the caller's transaction and
    /// under <see cref="_gate"/>. Memory is left alone: the caller stores the returned line in
    /// <see cref="_lines"/> only once its transaction has committed, so a transaction that fails
    /// has issued nothing. <paramref name="rotatedEpoch"/> also moves the session to that epoch.
    /// </summary>
    private Line Take(SqliteConnection connection, SqliteTransaction transaction, string provider, string sessionId,
        string key, string? rotatedEpoch)
    {
        if (!_lines.TryGetValue(key, out var line) || line.Issued == line.ReservedThrough)
            return Reserve(connection, transaction, provider, sessionId, key, rotatedEpoch);
        if (rotatedEpoch is null) return line with { Issued = line.Issued + 1 };

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE TranscriptCursors SET Epoch = $epoch WHERE SessionKey = $key";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$epoch", rotatedEpoch);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The transcript cursor disappeared");
        return new(rotatedEpoch, line.Issued + 1, line.ReservedThrough);
    }

    /// <summary>Makes the session's next block durable and issues its first number.</summary>
    private static Line Reserve(SqliteConnection connection, SqliteTransaction? transaction, string provider, string sessionId,
        string key, string? rotatedEpoch)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = rotatedEpoch is null
            ? """
              INSERT INTO TranscriptCursors (SessionKey, Epoch, LastSequence)
              VALUES ($key, $epoch, $block)
              ON CONFLICT(SessionKey) DO UPDATE SET
                  LastSequence = TranscriptCursors.LastSequence + $block
              RETURNING Epoch, LastSequence;
              """
            : """
              INSERT INTO TranscriptCursors (SessionKey, Epoch, LastSequence)
              VALUES ($key, $epoch, $block)
              ON CONFLICT(SessionKey) DO UPDATE SET
                  Epoch = excluded.Epoch,
                  LastSequence = TranscriptCursors.LastSequence + $block
              RETURNING Epoch, LastSequence;
              """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$epoch", rotatedEpoch ?? TranscriptOrdering.Epoch(provider, sessionId));
        command.Parameters.AddWithValue("$block", BlockSize);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Transcript sequence allocation returned no row");
        var line = new Line(reader.GetString(0), reader.GetInt64(1) - BlockSize + 1, reader.GetInt64(1));
        // Outside a transaction the write commits as the statement ends: end it here, so a commit
        // that fails throws before any number of the block is issued.
        reader.Read();
        return line;
    }

    private void EnsureSchema()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS TranscriptCursors (
                SessionKey TEXT PRIMARY KEY,
                Epoch TEXT NOT NULL,
                LastSequence INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS TranscriptRemoteRecords (
                SessionKey TEXT NOT NULL, NodeId TEXT NOT NULL, RuntimeId TEXT NOT NULL, Generation INTEGER NOT NULL,
                EventSequence INTEGER NOT NULL, EventId TEXT NOT NULL, PayloadDigest TEXT NOT NULL,
                Epoch TEXT NOT NULL, CanonicalSequence INTEGER NOT NULL, Persisted INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (SessionKey, NodeId, RuntimeId, Generation, EventSequence),
                UNIQUE (SessionKey, NodeId, RuntimeId, Generation, EventId)
            );
            CREATE TABLE IF NOT EXISTS TranscriptRotations (
                SessionKey TEXT NOT NULL,
                RollbackId TEXT NOT NULL,
                Epoch TEXT NOT NULL,
                RemovedFromSequence INTEGER NULL,
                RotationSequence INTEGER NOT NULL,
                PRIMARY KEY (SessionKey, RollbackId)
            );
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}

internal static class TranscriptOrdering
{
    public static string Epoch(string provider, string sessionId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"v1\n{provider}\n{sessionId}"));
        return Convert.ToHexString(bytes[..16]).ToLowerInvariant();
    }

    /// <summary>The epoch a rollback moves its session to, stable across a retried rollback.</summary>
    public static string RotatedEpoch(string provider, string sessionId, string rollbackId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"v2\n{provider}\n{sessionId}\n{rollbackId}"));
        return Convert.ToHexString(bytes[..16]).ToLowerInvariant();
    }

    /// <summary>
    /// A rolled-back session's snapshot: visible records are projected into the current epoch, and
    /// the rotation point is covered because no live event at or below it exists in that epoch.
    /// </summary>
    public static TranscriptCursor Cursor(
        TranscriptEpochView view,
        IReadOnlyList<UnifiedMessageRecord> history) => new()
    {
        Epoch = view.Epoch,
        ThroughSequence = Math.Max(view.RotationSequence, history
            .Where(message => message.Sequence.HasValue && message.Epoch == view.Epoch)
            .Select(message => message.Sequence!.Value)
            .DefaultIfEmpty(0)
            .Max()),
    };

    public static TranscriptCursor Cursor(
        string provider,
        string sessionId,
        IReadOnlyList<UnifiedMessageRecord> history)
    {
        var ordered = history.Where(message => message.Sequence.HasValue).ToList();
        var epoch = ordered.LastOrDefault(message => !string.IsNullOrWhiteSpace(message.Epoch))?.Epoch
            ?? Epoch(provider, sessionId);
        var through = ordered
            .Where(message => string.Equals(message.Epoch, epoch, StringComparison.Ordinal))
            .Select(message => message.Sequence!.Value)
            .DefaultIfEmpty(0)
            .Max();
        return new TranscriptCursor { Epoch = epoch, ThroughSequence = through };
    }
}
