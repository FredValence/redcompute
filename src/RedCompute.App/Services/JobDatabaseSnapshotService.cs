using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RedCompute.App.Data;
using RedCompute.Core.Storage;
using SQLitePCL;

namespace RedCompute.App.Services;

/// <summary>What a finished snapshot is, as the endpoint reports it.</summary>
public sealed record JobDatabaseSnapshotResult(
    string Path, long SizeBytes, string Sha256, long PageCount, long PageSize,
    double DurationSeconds, string QuickCheck, DateTimeOffset CreatedAt);

/// <summary>The snapshot failed; <see cref="QuickCheck"/> is set when the copy was made but did not verify.</summary>
public sealed class JobDatabaseSnapshotException(string message, string? quickCheck = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string? QuickCheck { get; } = quickCheck;
}

/// <summary>
/// A consistent copy of the job database (<c>redcompute.db</c>) while RedCompute keeps running, for the
/// RedLeaf off-site backup. SQLite's online backup API reads one snapshot of the source: the database
/// runs in WAL mode, so that read never blocks a writer (it only holds the checkpoint back, and the WAL
/// grows meanwhile). The copy keeps the source's page layout, so a block-deduplicating backup stores only
/// the pages that changed since the last night (<c>VACUUM INTO</c> would rewrite them all).
/// <para>The folder is <see cref="ComputeStorage.Backups"/>; nothing about it is stored in a row. A snapshot is
/// <c>redcompute-snapshot-&lt;UTC timestamp&gt;.db</c> (never mistakable for the live database), written under a
/// temporary name and renamed once verified. At most one finished snapshot stays: a successful new one removes
/// the older ones, and DELETE removes it. One at a time.</para>
/// </summary>
public sealed class JobDatabaseSnapshotService
{
    private const string NamePrefix = "redcompute-snapshot-";
    private const string TempMarker = ".tmp-";

    private readonly ComputeStorage _storage;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JobDatabaseSnapshotService(ComputeStorage storage) => _storage = storage;

    /// <summary>RedCompute's own folder for files it hands to a backup (<see cref="ComputeStorage.Backups"/>).</summary>
    public string SnapshotDirectory => _storage.Backups;

    /// <summary>The finished snapshots in the folder (at most one after any call returns), newest name last.</summary>
    public IReadOnlyList<string> FinishedSnapshots()
        => Directory.Exists(SnapshotDirectory)
            ? Directory.EnumerateFiles(SnapshotDirectory, NamePrefix + "*.db")
                .Where(path => FinishedName.IsMatch(Path.GetFileName(path))).Order(StringComparer.Ordinal).ToList()
            : [];

    private static readonly System.Text.RegularExpressions.Regex FinishedName =
        new(@"^redcompute-snapshot-\d{8}T\d{6}Z\.db$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public bool IsRunning => _gate.CurrentCount == 0;

    /// <summary>Test seam: runs on the snapshot thread after the copy, before verification.</summary>
    internal Action<string>? AfterCopy { get; set; }

    /// <summary>Null when a snapshot is already running; otherwise the finished snapshot (or throws).</summary>
    public async Task<JobDatabaseSnapshotResult?> TryCreateAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return null;
        try
        {
            var completion = new TaskCompletionSource<JobDatabaseSnapshotResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // A dedicated below-normal thread: RedCompute's request handling keeps the CPU. Background, so
            // a shutdown never waits for a 12 GB copy (the next snapshot clears the temp file it leaves).
            var thread = new Thread(() =>
            {
                try { completion.SetResult(Create()); }
                catch (Exception ex) { completion.SetException(ex); }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "job-database-snapshot",
            };
            thread.Start();
            return await completion.Task.ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Removes the finished snapshot. Null when one is running (it would be deleted under the writer).</summary>
    public bool? TryDelete()
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            var finished = FinishedSnapshots();
            foreach (var path in finished) DeleteDatabaseFiles(path);
            return finished.Count > 0;
        }
        finally { _gate.Release(); }
    }

    private JobDatabaseSnapshotResult Create()
    {
        var clock = Stopwatch.StartNew();
        var source = _storage.Database;
        if (!File.Exists(source))
            throw new JobDatabaseSnapshotException($"The job database does not exist at {source}.");

        Directory.CreateDirectory(SnapshotDirectory);
        // We hold the gate, so any temp file here is a leftover of a killed run.
        foreach (var stale in Directory.EnumerateFiles(SnapshotDirectory, NamePrefix + "*" + TempMarker + "*"))
            TryDeleteFile(stale);

        var createdAt = DateTimeOffset.UtcNow;
        var finalPath = Path.Combine(SnapshotDirectory,
            $"{NamePrefix}{createdAt:yyyyMMdd'T'HHmmss'Z'}.db");
        var temp = finalPath + TempMarker + Guid.NewGuid().ToString("N");
        try
        {
            long pageCount, pageSize;
            string quickCheck;

            using (var from = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = RedComputeDbContext.DatabaseFileName(source),
                    Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 60,
                }.ToString()))
            using (var to = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = RedComputeDbContext.DatabaseFileName(temp),
                    Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 60,
                }.ToString()))
            {
                from.Open();
                to.Open();
                // One backup step over the whole file = one read snapshot: consistent whatever the writers do.
                // Stepping in chunks would restart every time another connection commits, and on a database
                // that is written all day it would never finish.
                from.BackupDatabase(to);

                AfterCopy?.Invoke(temp);

                // One file, no side files: leave WAL mode in the copy (a header flag, one page).
                Scalar(to, "PRAGMA journal_mode=DELETE");
                quickCheck = Scalar(to, "PRAGMA quick_check") ?? "";
                pageCount = long.Parse(Scalar(to, "PRAGMA page_count") ?? "0");
                pageSize = long.Parse(Scalar(to, "PRAGMA page_size") ?? "0");
            }

            if (!string.Equals(quickCheck, "ok", StringComparison.Ordinal))
                throw new JobDatabaseSnapshotException(
                    "The snapshot did not pass PRAGMA quick_check, so it was discarded.", quickCheck);

            DeleteSideFiles(temp);
            var size = new FileInfo(temp).Length;
            var sha = Hash(temp);

            DurableFile.Commit(temp, finalPath);
            DeleteSideFiles(finalPath);
            // Only now, with the new one safely in place, older snapshots go: at most one stays.
            foreach (var older in FinishedSnapshots())
                if (!string.Equals(older, finalPath, StringComparison.Ordinal)) DeleteDatabaseFiles(older);
            return new JobDatabaseSnapshotResult(
                finalPath, size, sha, pageCount, pageSize,
                Math.Round(clock.Elapsed.TotalSeconds, 2), quickCheck, createdAt);
        }
        catch (JobDatabaseSnapshotException) { throw; }
        catch (Exception ex)
        {
            throw new JobDatabaseSnapshotException($"The snapshot failed: {ex.Message}", inner: ex);
        }
        finally
        {
            // Success moved the file; on any failure nothing of the attempt stays behind.
            DeleteDatabaseFiles(temp);
        }
    }

    /// <summary>
    /// Captures an exact WAL view for a coordinated Leaf snapshot. The coordinator supplies the
    /// history writer fence and acknowledges the pinned view before this participant releases it.
    /// The staging directory belongs exclusively to this capture.
    /// </summary>
    internal async Task<JobDatabaseSnapshotResult?> TryCapturePinnedAsync(
        string stagingDirectory, Func<CancellationToken, ValueTask<IAsyncDisposable>> enterHistoryFence,
        Func<CancellationToken, ValueTask> acknowledgePinned, TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(lifetime);
        var token = deadline.Token;
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false))
            return null;

        try
        {
            if (!Directory.Exists(stagingDirectory))
                throw new DirectoryNotFoundException("The private history staging directory is missing.");

            var clock = Stopwatch.StartNew();
            var finalPath = Path.Combine(stagingDirectory, "redcompute.db");
            if (File.Exists(finalPath))
                throw new IOException("The history staging output already exists.");
            var temp = Path.Combine(stagingDirectory, $"history-{Guid.NewGuid():N}.tmp");
            try
            {
                DateTimeOffset capturedAt;
                using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = _storage.Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
                }.ToString()))
                using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 1,
                }.ToString()))
                {
                    source.Open();
                    destination.Open();
                    SqliteTransaction? view = null;
                    try
                    {
                        await using (await enterHistoryFence(token).ConfigureAwait(false))
                        {
                            token.ThrowIfCancellationRequested();
                            if (Scalar(source, "PRAGMA journal_mode") != "wal")
                                throw new JobDatabaseSnapshotException("Online history capture requires SQLite WAL mode.");
                            view = source.BeginTransaction(deferred: true);
                            using var read = source.CreateCommand();
                            read.Transaction = view;
                            read.CommandText = "SELECT name FROM sqlite_schema LIMIT 1";
                            read.ExecuteScalar();
                            capturedAt = DateTimeOffset.UtcNow;
                            await acknowledgePinned(token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                        }

                        CopyPinnedPages(source, destination, token);
                    }
                    finally
                    {
                        view?.Dispose();
                    }
                }

                AfterCopy?.Invoke(temp);
                token.ThrowIfCancellationRequested();
                long pages;
                long pageSize;
                string quickCheck;
                using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = temp, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1,
                }.ToString()))
                {
                    copy.Open();
                    if (Scalar(copy, "PRAGMA journal_mode=DELETE") != "delete")
                        throw new JobDatabaseSnapshotException("The staged history could not become a standalone database.");
                    quickCheck = Scalar(copy, "PRAGMA quick_check") ?? "";
                    pages = long.Parse(Scalar(copy, "PRAGMA page_count") ?? "0");
                    pageSize = long.Parse(Scalar(copy, "PRAGMA page_size") ?? "0");
                }

                if (quickCheck != "ok")
                    throw new JobDatabaseSnapshotException("The staged history failed its integrity check.", quickCheck);
                DeleteSideFiles(temp);
                var size = new FileInfo(temp).Length;
                string sha;
                await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                token.ThrowIfCancellationRequested();
                File.Move(temp, finalPath);
                return new JobDatabaseSnapshotResult(finalPath, size, sha, pages, pageSize,
                    Math.Round(clock.Elapsed.TotalSeconds, 2), quickCheck, capturedAt);
            }
            finally
            {
                DeleteDatabaseFiles(temp);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Action? AfterPinnedBatch { get; set; }

    private void CopyPinnedPages(SqliteConnection source, SqliteConnection destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var backup = raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup is null || backup.IsInvalid)
            throw new JobDatabaseSnapshotException("SQLite could not start the pinned history backup.");

        int finish;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var result = raw.sqlite3_backup_step(backup, 128);
                if (result == raw.SQLITE_DONE)
                    break;
                if (result != raw.SQLITE_OK)
                    throw new JobDatabaseSnapshotException($"SQLite stopped copying pinned history (code {result}).");
                AfterPinnedBatch?.Invoke();
            }
        }
        finally
        {
            finish = raw.sqlite3_backup_finish(backup);
        }

        if (finish != raw.SQLITE_OK)
            throw new JobDatabaseSnapshotException($"SQLite could not finish the pinned history backup (code {finish}).");
    }


    private static string? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void DeleteDatabaseFiles(string path)
    {
        TryDeleteFile(path);
        DeleteSideFiles(path);
    }

    private static void DeleteSideFiles(string path)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" }) TryDeleteFile(path + suffix);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
