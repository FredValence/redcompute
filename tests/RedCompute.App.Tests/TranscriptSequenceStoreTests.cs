using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class TranscriptSequenceStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), $"redcompute-transcript-{Guid.NewGuid():N}");

    // The store reserves sequence numbers in blocks: one flushed write makes a block durable, and the
    // numbers inside it are handed out from memory. A restart starts above the reserved ceiling, so it
    // can skip numbers and can never issue one twice (journal 2026-11-28, 578b9fde).
    private const int Block = TranscriptSequenceStore.BlockSize;

    [Fact]
    public void A_restart_starts_above_everything_reserved_and_keeps_the_epoch()
    {
        var path = Path.Combine(_directory, "cursor.db");
        var first = new TranscriptSequenceStore(path);
        var one = first.Next("codex", "session-1");
        var two = first.Next("codex", "session-1");
        // No shutdown step exists: a crash and a clean stop leave the same row behind.
        var reopened = new TranscriptSequenceStore(path);
        var three = reopened.Next("codex", "session-1");
        var four = reopened.Next("codex", "session-1");

        Assert.Equal(1, one.Sequence);
        Assert.Equal(2, two.Sequence);
        Assert.Equal(Block + 1, three.Sequence);
        Assert.Equal(Block + 2, four.Sequence);
        Assert.Equal(one.Epoch, three.Epoch);
    }

    [Fact]
    public void One_durable_write_reserves_a_block_of_numbers()
    {
        var path = Path.Combine(_directory, "block.db");
        var store = new TranscriptSequenceStore(path);

        Assert.Equal(1, store.Next("codex", "session-1").Sequence);
        Assert.Equal(Block, ReservedThrough(path, "codex", "session-1"));
        for (var expected = 2; expected <= Block; expected++)
            Assert.Equal(expected, store.Next("codex", "session-1").Sequence);
        Assert.Equal(Block, ReservedThrough(path, "codex", "session-1"));

        Assert.Equal(Block + 1, store.Next("codex", "session-1").Sequence);
        Assert.Equal(2 * Block, ReservedThrough(path, "codex", "session-1"));
        // Another session's block is its own.
        Assert.Equal(1, store.Next("codex", "session-2").Sequence);
        Assert.Equal(2 * Block, ReservedThrough(path, "codex", "session-1"));
    }

    [Fact]
    public async Task Numbers_inside_a_reserved_block_need_no_database_write()
    {
        var path = Path.Combine(_directory, "held.db");
        var store = new TranscriptSequenceStore(path);
        Assert.Equal(1, store.Next("codex", "session-1").Sequence);

        // Another writer holds the database: only a refill has to wait for it.
        using var writer = OpenRaw(path);
        Execute(writer, "BEGIN IMMEDIATE");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var expected = 2; expected <= Block; expected++)
            Assert.Equal(expected, store.Next("codex", "session-1").Sequence);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"in-block numbers took {clock.Elapsed}");

        var refill = Task.Run(() => store.Next("codex", "session-1"));
        Assert.NotSame(refill, await Task.WhenAny(refill, Task.Delay(TimeSpan.FromMilliseconds(300))));
        Execute(writer, "COMMIT");
        Assert.Equal(Block + 1, (await refill).Sequence);
        Assert.Equal(2 * Block, ReservedThrough(path, "codex", "session-1"));
    }

    [Fact]
    public void A_refill_that_cannot_write_issues_nothing_and_the_next_one_continues_the_line()
    {
        var path = Path.Combine(_directory, "busy.db");
        var store = new TranscriptSequenceStore(path, busyTimeoutSeconds: 1);
        for (var expected = 1; expected <= Block; expected++)
            Assert.Equal(expected, store.Next("codex", "session-1").Sequence);

        using (var writer = OpenRaw(path))
        {
            Execute(writer, "BEGIN IMMEDIATE");
            Assert.ThrowsAny<SqliteException>(() => store.Next("codex", "session-1"));
            Execute(writer, "ROLLBACK");
        }

        Assert.Equal(Block + 1, store.Next("codex", "session-1").Sequence);
        Assert.Equal(2 * Block, ReservedThrough(path, "codex", "session-1"));
    }

    // Why the host admits one RedCompute per machine (HostInstance): two allocators on one database never
    // share a number, but only one of them can keep a session's numbers in order.
    [Fact]
    public void Two_allocators_on_one_database_never_issue_the_same_number()
    {
        var path = Path.Combine(_directory, "two.db");
        var predecessor = new TranscriptSequenceStore(path);
        var successor = new TranscriptSequenceStore(path);
        var issued = new List<long> { predecessor.Next("codex", "session-1").Sequence };

        issued.Add(successor.Next("codex", "session-1").Sequence);
        for (var i = 0; i < 2 * Block; i++)
        {
            issued.Add(predecessor.Next("codex", "session-1").Sequence);
            issued.Add(successor.Next("codex", "session-1").Sequence);
        }

        Assert.Equal(issued.Count, issued.Distinct().Count());
        Assert.Equal(1, issued[0]);
        Assert.Equal(Block + 1, issued[1]);
        // The inversion the single admission rules out: the predecessor's next number is below the successor's.
        Assert.Equal(2, issued[2]);
    }

    [Fact]
    public void A_rotation_takes_the_next_number_of_the_same_line_and_its_epoch_survives_a_restart()
    {
        var path = Path.Combine(_directory, "rotation.db");
        var store = new TranscriptSequenceStore(path);
        var one = store.Next("codex", "session-1");
        var two = store.Next("codex", "session-1");

        var rotation = store.Rotate("codex", "session-1", "rollback-1", removedFromSequence: 2);
        var after = store.Next("codex", "session-1");

        Assert.Equal(one.Epoch, two.Epoch);
        Assert.Equal(3, rotation.Sequence);
        Assert.NotEqual(one.Epoch, rotation.Epoch);
        Assert.Equal(new TranscriptStamp(rotation.Epoch, 4), after);
        Assert.Equal(Block, ReservedThrough(path, "codex", "session-1"));
        Assert.Equal(rotation, store.Rotate("codex", "session-1", "rollback-1", removedFromSequence: 2));
        Assert.Equal(new TranscriptStamp(rotation.Epoch, 5), store.Next("codex", "session-1"));

        var reopened = new TranscriptSequenceStore(path);
        Assert.Equal(new TranscriptStamp(rotation.Epoch, Block + 1), reopened.Next("codex", "session-1"));
        var view = reopened.CurrentView("codex", "session-1");
        Assert.NotNull(view);
        Assert.Equal((rotation.Epoch, 3L), (view.Epoch, view.RotationSequence));
        Assert.Equal([(2L, 3L)], view.RemovedRanges);
    }

    [Fact]
    public void A_rotation_at_a_block_boundary_or_after_a_restart_reserves_the_next_block()
    {
        var path = Path.Combine(_directory, "rotation-boundary.db");
        var store = new TranscriptSequenceStore(path);
        for (var i = 0; i < Block; i++) store.Next("codex", "session-1");

        var atBoundary = store.Rotate("codex", "session-1", "rollback-1", removedFromSequence: null);
        Assert.Equal(Block + 1, atBoundary.Sequence);
        Assert.Equal(2 * Block, ReservedThrough(path, "codex", "session-1"));
        Assert.Equal(new TranscriptStamp(atBoundary.Epoch, Block + 2), store.Next("codex", "session-1"));

        // A fresh process rolls back before it issued anything: the rotation point is above the old ceiling.
        var reopened = new TranscriptSequenceStore(path);
        var afterRestart = reopened.Rotate("codex", "session-1", "rollback-2", removedFromSequence: Block + 2);
        Assert.Equal(2 * Block + 1, afterRestart.Sequence);
        Assert.Equal(new TranscriptStamp(afterRestart.Epoch, 2 * Block + 2), reopened.Next("codex", "session-1"));

        // A session whose first event is a rotation.
        var fresh = reopened.Rotate("codex", "session-2", "rollback-1", removedFromSequence: null);
        Assert.Equal(1, fresh.Sequence);
        Assert.Equal(new TranscriptStamp(fresh.Epoch, 2), reopened.Next("codex", "session-2"));
    }

    [Fact]
    public void A_remote_reservation_takes_the_next_number_of_the_same_line_and_is_durable_on_its_own()
    {
        var path = Path.Combine(_directory, "remote-line.db");
        var binding = new RemoteTranscriptBinding("node-a", "runtime-a", 0);
        var one = RemoteRecord(1, "event-one", "first"u8);
        var two = RemoteRecord(2, "event-two", "second"u8);
        var store = new TranscriptSequenceStore(path);
        Assert.Equal(1, store.Next("codex", "session").Sequence);

        // A refused reservation consumes nothing.
        Assert.Throws<InvalidOperationException>(() => store.ReserveRemote("codex", "session", binding, two));
        var reserved = store.ReserveRemote("codex", "session", binding, one);
        Assert.Equal(2, reserved.Stamp.Sequence);
        Assert.Equal(3, store.Next("codex", "session").Sequence);
        Assert.Equal(Block, ReservedThrough(path, "codex", "session"));

        // The reservation itself was committed, inside the block: a restart finds it and issues above the block.
        var reopened = new TranscriptSequenceStore(path);
        Assert.Equal(reserved, reopened.ReserveRemote("codex", "session", binding, one));
        Assert.True(reopened.CompleteRemote("codex", "session", binding, one, reserved.Stamp));
        Assert.Equal(Block + 1, reopened.ReserveRemote("codex", "session", binding, two).Stamp.Sequence);
        Assert.Equal(Block + 2, reopened.Next("codex", "session").Sequence);
    }

    [Fact]
    public void Sessions_streaming_at_once_each_keep_a_contiguous_line_across_block_boundaries()
    {
        var path = Path.Combine(_directory, "many.db");
        var store = new TranscriptSequenceStore(path);
        const int sessions = 8, each = 3 * Block + 7;

        var stamps = Enumerable.Range(0, sessions * each)
            .AsParallel().WithDegreeOfParallelism(16)
            .Select(index => (Session: index % sessions, Stamp: store.Next("codex", $"session-{index % sessions}")))
            .ToArray();

        foreach (var session in stamps.GroupBy(item => item.Session))
        {
            Assert.Equal(Enumerable.Range(1, each).Select(value => (long)value),
                session.Select(item => item.Stamp.Sequence).Order());
            Assert.Equal(4 * Block, ReservedThrough(path, "codex", $"session-{session.Key}"));
        }
    }

    private static long ReservedThrough(string path, string provider, string sessionId)
    {
        using var connection = OpenRaw(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT LastSequence FROM TranscriptCursors WHERE SessionKey = $key";
        command.Parameters.AddWithValue("$key", $"{provider}\n{sessionId}");
        return (long)command.ExecuteScalar()!;
    }

    private static SqliteConnection OpenRaw(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Remote_receipts_reuse_the_canonical_record_and_ack_only_persisted_prefixes_after_restart()
    {
        var path = Path.Combine(_directory, "remote.db");
        var binding = new RemoteTranscriptBinding("node-a", "runtime-a", 0);
        var one = RemoteRecord(1, "event-one", "first"u8);
        var two = RemoteRecord(2, "event-two", "second"u8);
        var store = new TranscriptSequenceStore(path);
        var local = store.Next("codex", "session");
        var reserved = store.ReserveRemote("codex", "session", binding, one);
        Assert.Equal(2, reserved.Stamp.Sequence);
        Assert.Equal(local.Epoch, reserved.Stamp.Epoch);
        Assert.False(reserved.Persisted);
        Assert.Equal(0, store.RemotePersistedThrough("codex", "session", binding));
        Assert.Throws<InvalidOperationException>(() => store.ReserveRemote("codex", "session", binding, two));

        // Simulate a process restart after the canonical append was sent, before its outcome was checkpointed.
        var reopened = new TranscriptSequenceStore(path);
        Assert.Equal(reserved, reopened.ReserveRemote("codex", "session", binding, one));
        Assert.Equal(0, reopened.RemotePersistedThrough("codex", "session", binding));
        Assert.Throws<InvalidOperationException>(() => reopened.CompleteRemote("codex", "session", binding, one, local));
        Assert.True(reopened.CompleteRemote("codex", "session", binding, one, reserved.Stamp));
        Assert.False(reopened.CompleteRemote("codex", "session", binding, one, reserved.Stamp));

        var reconnected = new TranscriptSequenceStore(path);
        var retry = reconnected.ReserveRemote("codex", "session", binding, one);
        Assert.True(retry.Persisted);
        Assert.Equal(reserved.Stamp, retry.Stamp);
        Assert.Equal(1, reconnected.RemotePersistedThrough("codex", "session", binding));
        var next = reconnected.ReserveRemote("codex", "session", binding, two);
        // Each reopened store stands for a restart, and a restart issues above the reserved block.
        Assert.Equal(Block + 1, next.Stamp.Sequence);
        Assert.Equal(local.Epoch, next.Stamp.Epoch);
        Assert.Equal(1, reconnected.RemotePersistedThrough("codex", "session", binding));
        Assert.Throws<InvalidOperationException>(() =>
            reconnected.ReserveRemote("codex", "session", binding, one with { EventId = "different" }));
        Assert.Throws<InvalidOperationException>(() =>
            reconnected.ReserveRemote("codex", "session", binding, RemoteRecord(1, "event-one", "changed"u8)));
        Assert.Throws<InvalidOperationException>(() =>
            reconnected.ReserveRemote("codex", "session", binding, two with { EventId = one.EventId }));
    }

    [Fact]
    public void Remote_binding_generation_starts_a_new_source_prefix_in_the_same_canonical_epoch()
    {
        var store = new TranscriptSequenceStore(Path.Combine(_directory, "generation.db"));
        var before = new RemoteTranscriptBinding("node-a", "runtime-a", 0);
        var after = new RemoteTranscriptBinding("node-b", "runtime-b", 1);
        var one = RemoteRecord(1, "event-one", "first"u8);
        var original = store.ReserveRemote("codex", "session", before, one);
        Assert.True(store.CompleteRemote("codex", "session", before, one, original.Stamp));

        var next = store.ReserveRemote("codex", "session", after, one);
        Assert.Equal(original.Stamp.Epoch, next.Stamp.Epoch);
        Assert.Equal(original.Stamp.Sequence + 1, next.Stamp.Sequence);
        Assert.Equal(0, store.RemotePersistedThrough("codex", "session", after));
        Assert.Equal(1, store.RemotePersistedThrough("codex", "session", before));
    }

    private static RemoteTranscriptRecord RemoteRecord(long sequence, string eventId, ReadOnlySpan<byte> payload) =>
        new(sequence, eventId, Convert.ToHexString(SHA256.HashData(payload)));

    [Fact]
    public void SessionsHaveIndependentStableEpochsAndSequences()
    {
        var store = new TranscriptSequenceStore(Path.Combine(_directory, "independent.db"));
        var first = store.Next("codex", "session-1");
        var other = store.Next("codex", "session-2");

        Assert.Equal(1, first.Sequence);
        Assert.Equal(1, other.Sequence);
        Assert.NotEqual(first.Epoch, other.Epoch);
    }

    [Fact]
    public void ConcurrentAllocationNeverDuplicatesOrReordersASequence()
    {
        var store = new TranscriptSequenceStore(Path.Combine(_directory, "concurrent.db"));
        var stamps = Enumerable.Range(0, 64)
            .AsParallel()
            .Select(_ => store.Next("codex", "session-1"))
            .ToArray();

        Assert.Equal(64, stamps.Select(stamp => stamp.Sequence).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 64).Select(value => (long)value),
            stamps.Select(stamp => stamp.Sequence).Order());
        Assert.Single(stamps.Select(stamp => stamp.Epoch).Distinct());
    }

    [Fact]
    public void SnapshotCursorNeverAdvancesPastReturnedDurableRecords()
    {
        var history = new List<UnifiedMessageRecord>
        {
            Message("epoch", 4),
            Message("epoch", 7),
        };

        var cursor = TranscriptOrdering.Cursor("codex", "session-1", history);

        Assert.Equal("epoch", cursor.Epoch);
        Assert.Equal(7, cursor.ThroughSequence);
    }

    private static UnifiedMessageRecord Message(string epoch, long sequence) => new()
    {
        Id = sequence,
        SessionId = "session-1",
        Role = "assistant",
        EventType = "text",
        Epoch = epoch,
        Sequence = sequence,
        Timestamp = DateTimeOffset.UtcNow,
    };

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
