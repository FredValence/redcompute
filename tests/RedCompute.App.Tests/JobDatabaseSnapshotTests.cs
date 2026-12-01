using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Data;
using RedCompute.App.Services;
using RedCompute.Core.Storage;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class JobDatabaseSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-snapshot-" + Guid.NewGuid().ToString("N"));
    private readonly ComputeStorage _storage;

    public JobDatabaseSnapshotTests()
    {
        Directory.CreateDirectory(_root);
        _storage = new ComputeStorage(_root, Path.Combine(_root, "suite"), isRelocated: true);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Pinned_history_keeps_the_drained_view_across_new_commits()
    {
        CreateSourceDatabase(1_000);
        var service = new JobDatabaseSnapshotService(_storage);
        var staging = Directory.CreateDirectory(Path.Combine(_root, "capture")).FullName;
        var fenceHeld = false;
        var afterBatch = false;

        ValueTask<IAsyncDisposable> Fence(CancellationToken token)
        {
            fenceHeld = true;
            return ValueTask.FromResult<IAsyncDisposable>(new TestHistoryFence(() =>
            {
                fenceHeld = false;
                using var writer = new SqliteConnection(ConnectionString(_storage.Database));
                writer.Open();
                Exec(writer, "BEGIN; DELETE FROM Jobs WHERE Id <= 5; INSERT INTO Jobs VALUES (2001, X'01'); COMMIT;");
            }));
        }

        service.AfterPinnedBatch = () =>
        {
            Assert.False(fenceHeld);
            if (afterBatch) return;
            afterBatch = true;
            using var writer = new SqliteConnection(ConnectionString(_storage.Database));
            writer.Open();
            Exec(writer, "INSERT INTO Jobs VALUES (2002, X'02');");
        };

        var snapshot = await service.TryCapturePinnedAsync(staging, Fence, _ =>
        {
            Assert.True(fenceHeld);
            return ValueTask.CompletedTask;
        }, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.True(afterBatch);
        Assert.Equal(997, Count(_storage.Database));
        Assert.Equal(1000, Count(snapshot.Path));
        Assert.Equal("ok", snapshot.QuickCheck);
        Assert.Single(Directory.GetFiles(staging));
        Assert.Empty(BackupFolderFiles());
    }

    [Fact]
    public async Task Cancelled_pinned_history_discards_partial_output_and_allows_retry()
    {
        CreateSourceDatabase(1_000);
        var service = new JobDatabaseSnapshotService(_storage);
        var staging = Directory.CreateDirectory(Path.Combine(_root, "capture")).FullName;
        using var cancellation = new CancellationTokenSource();
        var releaseCount = 0;
        ValueTask<IAsyncDisposable> Fence(CancellationToken token)
            => ValueTask.FromResult<IAsyncDisposable>(new TestHistoryFence(() => releaseCount++));

        service.AfterPinnedBatch = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TryCapturePinnedAsync(
            staging, Fence, _ => ValueTask.CompletedTask, TimeSpan.FromSeconds(10), cancellation.Token));
        Assert.Equal(1, releaseCount);
        Assert.False(service.IsRunning);
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging));

        using (var writer = new SqliteConnection(ConnectionString(_storage.Database)))
        {
            writer.Open();
            Exec(writer, "PRAGMA wal_checkpoint(TRUNCATE);");
            var wal = _storage.Database + "-wal";
            Assert.Equal(0, File.Exists(wal) ? new FileInfo(wal).Length : 0);
            Exec(writer, "INSERT INTO Jobs VALUES (2001, X'01');");
        }

        service.AfterPinnedBatch = null;
        var retry = await service.TryCapturePinnedAsync(staging, Fence, _ => ValueTask.CompletedTask,
            TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.NotNull(retry);
        Assert.Equal(1001, Count(retry.Path));
        Assert.Equal(2, releaseCount);
    }

    private sealed class TestHistoryFence(Action release) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            release();
            return ValueTask.CompletedTask;
        }
    }


    private static string ConnectionString(string path)
        => new SqliteConnectionStringBuilder
        {
            DataSource = RedComputeDbContext.DatabaseFileName(path),
            Pooling = false,
        }.ToString();

    private void CreateSourceDatabase(int rows)
    {
        using var db = new SqliteConnection(ConnectionString(_storage.Database));
        db.Open();
        Exec(db, "PRAGMA journal_mode=WAL");
        Exec(db, "CREATE TABLE Jobs (Id INTEGER PRIMARY KEY, Payload BLOB NOT NULL)");
        using var tx = db.BeginTransaction();
        for (var i = 0; i < rows; i++)
            Exec(db, $"INSERT INTO Jobs (Payload) VALUES (randomblob(2000))");
        tx.Commit();
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Count(string path)
    {
        using var db = new SqliteConnection(ConnectionString(path));
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs";
        return (long)command.ExecuteScalar()!;
    }

    private string[] BackupFolderFiles()
        => Directory.Exists(Path.Combine(_root, "backups"))
            ? Directory.GetFiles(Path.Combine(_root, "backups")).Select(Path.GetFileName).Order().ToArray()!
            : [];

    [Fact]
    public async Task Offline_command_writes_a_verified_snapshot_receipt()
    {
        CreateSourceDatabase(3);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await JobDatabaseSnapshotCommand.WriteAsync(new JobDatabaseSnapshotService(_storage), output, error);

        Assert.Equal(0, exit);
        Assert.Empty(error.ToString());
        using var receipt = JsonDocument.Parse(output.ToString());
        var root = receipt.RootElement;
        var snapshot = root.GetProperty("path").GetString()!;
        Assert.Equal(3, Count(snapshot));
        Assert.Equal("ok", root.GetProperty("quickCheck").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(snapshot))), root.GetProperty("sha256").GetString());
    }

    [Fact]
    public void Windows_database_name_preserves_pool_keys_until_a_native_sidecar_reaches_the_limit()
    {
        if (!OperatingSystem.IsWindows()) return;

        const int belowJournalLimit = 251;
        const string drive = @"C:\";
        const string extension = ".db";
        var below = drive + new string('d', belowJournalLimit - drive.Length - extension.Length) + extension;
        var atLimit = below.Insert(drive.Length, "d");
        Assert.Equal(below, RedComputeDbContext.DatabaseFileName(below));
        Assert.Equal(@"\\?\" + atLimit, RedComputeDbContext.DatabaseFileName(atLimit));
        Assert.Equal(@"\\?\" + atLimit, RedComputeDbContext.DatabaseFileName(@"\\?\" + atLimit));
        Assert.Equal(":memory:", RedComputeDbContext.DatabaseFileName(":memory:"));
    }

    [Fact]
    public async Task Ordinary_snapshot_preserves_history_and_native_WAL_sidecars_beyond_the_Windows_path_limit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sourceRoot = _root;
        while (sourceRoot.Length < 280)
            sourceRoot = Path.Combine(sourceRoot, "folder with spaces # % \u00e9 " + new string('d', 28));
        var storage = new ComputeStorage(sourceRoot, Path.Combine(_root, "suite"), isRelocated: true);
        Directory.CreateDirectory(storage.DataRoot);
        Assert.True(storage.Database.Length > 260);

        using var writer = RedComputeDbContext.OpenServerDatabase(storage.Database, timeoutSeconds: 1);
        Exec(writer, "PRAGMA journal_mode=WAL");
        Exec(writer, "CREATE TABLE Jobs (Id INTEGER PRIMARY KEY, Payload BLOB NOT NULL)");
        Exec(writer, "INSERT INTO Jobs VALUES (1, X'01')");
        Assert.True(File.Exists(storage.Database + "-wal"));
        Assert.True(File.Exists(storage.Database + "-shm"));

        var service = new JobDatabaseSnapshotService(storage);
        var captured = await service.TryCreateAsync();
        Assert.NotNull(captured);
        Assert.Equal("ok", captured.QuickCheck);
        Assert.True(captured.Path.Length > 260);
        Assert.Equal(1, Count(captured.Path));
        var bytes = await File.ReadAllBytesAsync(captured.Path);
        Assert.Equal(bytes.LongLength, captured.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), captured.Sha256);
        Assert.Equal(captured.Path, Assert.Single(Directory.GetFiles(storage.Backups)));
    }

    [Fact]
    public async Task Snapshot_under_concurrent_writes_is_consistent_and_lands_under_the_storage_root()
    {
        CreateSourceDatabase(20_000);
        var service = new JobDatabaseSnapshotService(_storage);
        long before = Count(_storage.Database);

        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            using var db = new SqliteConnection(ConnectionString(_storage.Database));
            db.Open();
            Exec(db, "PRAGMA busy_timeout=10000");
            while (!stop.IsCancellationRequested)
                Exec(db, "INSERT INTO Jobs (Payload) VALUES (randomblob(2000))");
        });
        while (Count(_storage.Database) == before) await Task.Delay(5); // writer is running

        var result = await service.TryCreateAsync();
        var after = Count(_storage.Database);
        stop.Cancel();
        await writer;

        Assert.NotNull(result);
        Assert.Equal("ok", result.QuickCheck);
        Assert.Equal(_storage.Backups, Path.GetDirectoryName(result.Path));
        Assert.Matches(@"^redcompute-snapshot-\d{8}T\d{6}Z\.db$", Path.GetFileName(result.Path));
        var snapshotRows = Count(result.Path);
        Assert.InRange(snapshotRows, before, after);
        Assert.Equal(new FileInfo(result.Path).Length, result.SizeBytes);
        Assert.Equal(result.PageCount * result.PageSize, result.SizeBytes);
        using (var stream = File.OpenRead(result.Path))
            Assert.Equal(Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), result.Sha256);
        // One file, nothing else: no temp copy, no WAL/SHM beside the snapshot.
        Assert.Equal([Path.GetFileName(result.Path)], BackupFolderFiles());
    }

    [Fact]
    public async Task A_second_snapshot_while_one_runs_is_refused_until_it_finishes()
    {
        CreateSourceDatabase(100);
        var service = new JobDatabaseSnapshotService(_storage);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.AfterCopy = _ => { reached.Set(); release.Wait(TimeSpan.FromSeconds(30)); };

        var first = service.TryCreateAsync();
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
        Assert.True(service.IsRunning);
        Assert.Null(await service.TryCreateAsync());
        Assert.Null(service.TryDelete()); // would delete under the writer

        release.Set();
        Assert.NotNull(await first);
        Assert.False(service.IsRunning);
        service.AfterCopy = null;
        Assert.NotNull(await service.TryCreateAsync());
    }

    [Fact]
    public async Task A_failed_snapshot_leaves_no_temp_file_and_keeps_the_previous_snapshot()
    {
        CreateSourceDatabase(100);
        var service = new JobDatabaseSnapshotService(_storage);
        var good = await service.TryCreateAsync();
        Assert.NotNull(good);
        var goodBytes = File.ReadAllBytes(good.Path);

        service.AfterCopy = temp =>
        {
            Assert.Contains(".tmp-", temp); // it really is writing under a temporary name
            throw new IOException("disk went away");
        };
        var ex = await Assert.ThrowsAsync<JobDatabaseSnapshotException>(service.TryCreateAsync);
        Assert.Contains("disk went away", ex.Message);

        Assert.Equal([Path.GetFileName(good.Path)], BackupFolderFiles());
        Assert.Equal(goodBytes, File.ReadAllBytes(good.Path));
        Assert.False(service.IsRunning); // the gate is released: the next run may start
    }

    [Fact]
    public async Task A_temp_file_left_by_a_killed_run_is_cleared_by_the_next_snapshot()
    {
        CreateSourceDatabase(10);
        Directory.CreateDirectory(Path.Combine(_root, "backups"));
        File.WriteAllText(Path.Combine(_root, "backups", "redcompute-snapshot-20200101T000000Z.db.tmp-dead"), "partial");

        var service = new JobDatabaseSnapshotService(_storage);
        var made = await service.TryCreateAsync();
        Assert.Equal([Path.GetFileName(made!.Path)], BackupFolderFiles());
    }

    [Fact]
    public async Task Missing_database_fails_without_creating_anything_and_never_creates_the_source()
    {
        var service = new JobDatabaseSnapshotService(_storage);
        await Assert.ThrowsAsync<JobDatabaseSnapshotException>(service.TryCreateAsync);
        Assert.False(File.Exists(_storage.Database));
        Assert.Empty(BackupFolderFiles());
    }

    [Fact]
    public async Task A_new_snapshot_replaces_the_older_one_and_a_failed_one_keeps_it()
    {
        CreateSourceDatabase(10);
        Directory.CreateDirectory(_storage.Backups);
        var older = Path.Combine(_storage.Backups, "redcompute-snapshot-20200101T000000Z.db");
        File.WriteAllText(older, "old");
        File.WriteAllText(Path.Combine(_storage.Backups, "unrelated.db"), "keep"); // not ours: never touched
        var service = new JobDatabaseSnapshotService(_storage);

        service.AfterCopy = _ => throw new IOException("boom");
        await Assert.ThrowsAsync<JobDatabaseSnapshotException>(service.TryCreateAsync);
        Assert.True(File.Exists(older)); // a failure removes nothing

        service.AfterCopy = null;
        var made = await service.TryCreateAsync();
        Assert.Equal(new[] { Path.GetFileName(made!.Path), "unrelated.db" }.Order(), BackupFolderFiles());
        Assert.True(service.TryDelete());
        Assert.Equal(["unrelated.db"], BackupFolderFiles());
    }

    [Fact]
    public async Task Delete_removes_the_snapshot_and_reports_whether_there_was_one()
    {
        CreateSourceDatabase(10);
        var service = new JobDatabaseSnapshotService(_storage);
        Assert.False(service.TryDelete());
        await service.TryCreateAsync();
        Assert.True(service.TryDelete());
        Assert.Empty(BackupFolderFiles());
    }

    // ---- the endpoints ----

    private static ClaimsPrincipal Kernel(params Claim[] extra)
        => new(new ClaimsIdentity(
            [new Claim("client_id", "redleaf"), new Claim("compute_provenance", "true"), .. extra], "signed"));

    private async Task<(int Status, JsonDocument? Body)> Call(string method, ClaimsPrincipal? user, JobDatabaseSnapshotService service)
    {
        var builder = WebApplication.CreateSlimBuilder();
        await using var app = builder.Build();
        var registry = new EndpointRegistry(app);
        BackupEndpoints.Map(registry, service);
        var route = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/backups/job-database"
                && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services };
        if (user is not null) context.User = user;
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        await route.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        var body = context.Response.Body.Length == 0 ? null : await JsonDocument.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, body);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("ordinary-user")]
    [InlineData("other-client")]
    [InlineData("execution-token")]
    public async Task Callers_other_than_the_kernel_service_are_refused_and_nothing_is_written(string caller)
    {
        CreateSourceDatabase(10);
        ClaimsPrincipal? user = caller switch
        {
            "anonymous" => null,
            "ordinary-user" => new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "laurent")], "signed")),
            "other-client" => new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("client_id", "nova"), new Claim("compute_provenance", "true")], "signed")),
            _ => Kernel(new Claim("token_use", "execution")),
        };
        var service = new JobDatabaseSnapshotService(_storage);

        foreach (var method in new[] { "POST", "DELETE" })
        {
            var (status, _) = await Call(method, user, service);
            Assert.Equal(403, status);
        }
        Assert.Empty(BackupFolderFiles());
    }

    [Fact]
    public async Task The_kernel_service_gets_the_snapshot_and_can_delete_it()
    {
        CreateSourceDatabase(50);
        var service = new JobDatabaseSnapshotService(_storage);

        var (status, body) = await Call("POST", Kernel(), service);
        Assert.Equal(200, status);
        var root = body!.RootElement;
        Assert.Equal(Assert.Single(service.FinishedSnapshots()), root.GetProperty("path").GetString());
        Assert.Equal("ok", root.GetProperty("quickCheck").GetString());
        Assert.Equal(64, root.GetProperty("sha256").GetString()!.Length);
        Assert.True(root.GetProperty("pageCount").GetInt64() > 0);
        Assert.True(root.GetProperty("durationSeconds").GetDouble() >= 0);

        var (deleteStatus, deleteBody) = await Call("DELETE", Kernel(), service);
        Assert.Equal(200, deleteStatus);
        Assert.True(deleteBody!.RootElement.GetProperty("deleted").GetBoolean());
        Assert.Empty(BackupFolderFiles());
    }

    [Fact]
    public async Task The_endpoint_answers_409_while_a_snapshot_runs()
    {
        CreateSourceDatabase(50);
        var service = new JobDatabaseSnapshotService(_storage);
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        service.AfterCopy = _ => { reached.Set(); release.Wait(TimeSpan.FromSeconds(30)); };
        var running = service.TryCreateAsync();
        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));

        Assert.Equal(409, (await Call("POST", Kernel(), service)).Status);
        Assert.Equal(409, (await Call("DELETE", Kernel(), service)).Status);

        release.Set();
        await running;
    }

    [Fact]
    public async Task A_failed_snapshot_is_a_500_with_a_message()
    {
        var service = new JobDatabaseSnapshotService(_storage); // no database
        var (status, body) = await Call("POST", Kernel(), service);
        Assert.Equal(500, status);
        Assert.Equal("snapshot_failed", body!.RootElement.GetProperty("error").GetString());
        Assert.Empty(BackupFolderFiles());
    }

    [Fact]
    public void The_snapshot_path_follows_a_relocated_data_root()
    {
        var other = Path.Combine(_root, "elsewhere");
        var storage = ComputeStorage.FromEnvironment(
            name => name == ComputeStorage.DataRootVariable ? other : null, _ => _root);
        Assert.Equal(Path.Combine(other, "backups"), storage.Backups);
        Assert.Equal(storage.Backups, new JobDatabaseSnapshotService(storage).SnapshotDirectory);
    }
}
