using Microsoft.Data.Sqlite;
using RedCompute.App.Services.Hardware;
using RedCompute.Core.Hardware;

namespace RedCompute.App.Services.Nodes;

public sealed record NodeHistorySample(long At, double? CpuPercent, ulong? RamUsedBytes, ulong? RamTotalBytes,
    double? GpuPercent, ulong? DiskUsedBytes, ulong? DiskTotalBytes)
{
    internal static NodeHistorySample Capture(HardwareSnapshot snapshot, DateTimeOffset at, DiskCapacity? disk)
    {
        var ram = snapshot.Ram;
        var ramAvailable = ram.TotalBytes > 0 && ram.UsedBytes <= ram.TotalBytes && ram.TotalBytes <= long.MaxValue;
        var diskAvailable = disk is { TotalBytes: > 0 and <= long.MaxValue } && disk.FreeBytes <= disk.TotalBytes;
        return new NodeHistorySample(at.ToUnixTimeSeconds(),
            snapshot.Cpu.CoreCount > 0 && snapshot.Cpu.UsageAvailable != false ? Percent(snapshot.Cpu.UsagePercent) : null,
            ramAvailable ? ram.UsedBytes : null, ramAvailable ? ram.TotalBytes : null,
            MaxGpu(snapshot), diskAvailable ? disk!.TotalBytes - disk.FreeBytes : null, diskAvailable ? disk!.TotalBytes : null);
    }

    internal static double? MaxGpu(HardwareSnapshot snapshot) => snapshot.Gpus
        .Where(gpu => gpu.UtilizationAvailable != false)
        .Select(gpu => Percent(gpu.UtilizationPercent)).DefaultIfEmpty().Max();

    private static double? Percent(double value) => double.IsFinite(value) && value is >= 0 and <= 100 ? value : null;
}

public sealed record NodeHistoryView(long From, long Until, IReadOnlyList<NodeHistorySample> Samples);

/// <summary>One compact point per node and minute, in a database separate from job and session writes.</summary>
public sealed class NodeHistoryStore(string databasePath)
{
    public const int RetentionSeconds = 7 * 24 * 60 * 60;
    private const string Columns = "at, cpu, ram_used, ram_total, gpu, disk_used, disk_total";
    private readonly object _schemaGate = new();
    private bool _schemaReady;

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = 2,
        }.ToString());
        try
        {
            db.Open();
            lock (_schemaGate)
            {
                if (!_schemaReady)
                {
                    using var schema = db.CreateCommand();
                    schema.CommandText = """
                        PRAGMA journal_mode=WAL;
                        CREATE TABLE IF NOT EXISTS node_history (
                            node_id TEXT NOT NULL, minute INTEGER NOT NULL, at INTEGER NOT NULL,
                            cpu REAL, ram_used INTEGER, ram_total INTEGER, gpu REAL, disk_used INTEGER, disk_total INTEGER,
                            PRIMARY KEY (node_id, minute)
                        ) WITHOUT ROWID;
                        CREATE INDEX IF NOT EXISTS node_history_minute ON node_history(minute);
                        """;
                    schema.ExecuteNonQuery();
                    _schemaReady = true;
                }
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal void Write(IEnumerable<KeyValuePair<string, NodeHistorySample>> samples, DateTimeOffset now)
    {
        var cutoff = now.ToUnixTimeSeconds() - RetentionSeconds;
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM node_history WHERE minute < $cutoffMinute OR (minute = $cutoffMinute AND at <= $cutoff);";
        command.Parameters.AddWithValue("$cutoffMinute", cutoff / 60);
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.ExecuteNonQuery();

        command.CommandText = $"""
            INSERT INTO node_history (node_id, minute, {Columns})
            VALUES ($node, $minute, $at, $cpu, $ramUsed, $ramTotal, $gpu, $diskUsed, $diskTotal)
            ON CONFLICT (node_id, minute) DO UPDATE SET at = excluded.at, cpu = excluded.cpu,
                ram_used = excluded.ram_used, ram_total = excluded.ram_total, gpu = excluded.gpu,
                disk_used = excluded.disk_used, disk_total = excluded.disk_total
            WHERE excluded.at >= node_history.at;
            """;
        command.Parameters.Clear();
        var node = command.Parameters.Add("$node", SqliteType.Text);
        var minute = command.Parameters.Add("$minute", SqliteType.Integer);
        var at = command.Parameters.Add("$at", SqliteType.Integer);
        var cpu = command.Parameters.Add("$cpu", SqliteType.Real);
        var ramUsed = command.Parameters.Add("$ramUsed", SqliteType.Integer);
        var ramTotal = command.Parameters.Add("$ramTotal", SqliteType.Integer);
        var gpu = command.Parameters.Add("$gpu", SqliteType.Real);
        var diskUsed = command.Parameters.Add("$diskUsed", SqliteType.Integer);
        var diskTotal = command.Parameters.Add("$diskTotal", SqliteType.Integer);
        foreach (var (nodeId, sample) in samples)
        {
            if (sample.At <= cutoff || (sample.CpuPercent is null && sample.RamUsedBytes is null
                && sample.GpuPercent is null && sample.DiskUsedBytes is null)) continue;
            node.Value = nodeId;
            minute.Value = sample.At / 60;
            at.Value = sample.At;
            cpu.Value = (object?)sample.CpuPercent ?? DBNull.Value;
            ramUsed.Value = SqlBytes(sample.RamUsedBytes);
            ramTotal.Value = SqlBytes(sample.RamTotalBytes);
            gpu.Value = (object?)sample.GpuPercent ?? DBNull.Value;
            diskUsed.Value = SqlBytes(sample.DiskUsedBytes);
            diskTotal.Value = SqlBytes(sample.DiskTotalBytes);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal NodeHistoryView Read(string nodeId, int seconds, long? after, DateTimeOffset now)
    {
        var until = now.ToUnixTimeSeconds();
        var from = until - seconds;
        var lowerBound = Math.Max(from, after.GetValueOrDefault(from));
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"""
            SELECT {Columns} FROM node_history
            WHERE node_id = $node AND minute BETWEEN $firstMinute AND $lastMinute
              AND at > $lowerBound AND at <= $until
            ORDER BY minute;
            """;
        command.Parameters.AddWithValue("$node", nodeId);
        command.Parameters.AddWithValue("$firstMinute", lowerBound / 60);
        command.Parameters.AddWithValue("$lastMinute", until / 60);
        command.Parameters.AddWithValue("$lowerBound", lowerBound);
        command.Parameters.AddWithValue("$until", until);
        using var rows = command.ExecuteReader();
        var samples = new List<NodeHistorySample>();
        while (rows.Read())
        {
            samples.Add(new NodeHistorySample(rows.GetInt64(0), Number(rows, 1), Bytes(rows, 2), Bytes(rows, 3),
                Number(rows, 4), Bytes(rows, 5), Bytes(rows, 6)));
        }
        return new NodeHistoryView(from, until, samples);
    }

    private static object SqlBytes(ulong? value) => value is { } bytes ? (long)bytes : DBNull.Value;
    private static ulong? Bytes(SqliteDataReader rows, int index) => rows.IsDBNull(index) ? null : (ulong)rows.GetInt64(index);
    private static double? Number(SqliteDataReader rows, int index) => rows.IsDBNull(index) ? null : rows.GetDouble(index);
}

/// <summary>Reuses the current local snapshot and batches the existing remote reports into one write per minute.</summary>
internal sealed class NodeHistoryRecorder : IAsyncDisposable
{
    private readonly NodeHistoryStore _store;
    private readonly HardwareMonitorService _hardware;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private Dictionary<string, (NodeHistorySample Latest, NodeHistorySample? Previous)> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private DiskCapacity? _localDisk;

    public NodeHistoryRecorder(NodeHistoryStore store, HardwareMonitorService hardware, Action<string> log)
    {
        _store = store;
        _hardware = hardware;
        _log = log;
        _worker = Task.Run(RunAsync);
    }

    public DiskCapacity? LocalDisk => Volatile.Read(ref _localDisk);

    public void ObserveRemote(HardwareSnapshot snapshot)
    {
        var sample = NodeHistorySample.Capture(snapshot, DateTimeOffset.UtcNow, snapshot.Disk);
        lock (_gate)
        {
            _pending.TryGetValue(snapshot.NodeId, out var pending);
            var previous = pending.Latest is { } latest && latest.At / 60 != sample.At / 60
                ? latest : pending.Previous;
            _pending[snapshot.NodeId] = (sample, previous);
        }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try { Flush(includeLocal: true); }
                catch (SqliteException error) { _log($"[Nodes] Hardware history could not be saved: {error.Message}"); }
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void Flush(bool includeLocal)
    {
        Dictionary<string, (NodeHistorySample Latest, NodeHistorySample? Previous)> pending;
        lock (_gate)
        {
            pending = _pending;
            _pending = new(StringComparer.Ordinal);
        }

        var samples = new List<KeyValuePair<string, NodeHistorySample>>(pending.Count + 1);
        foreach (var (nodeId, pair) in pending)
        {
            if (pair.Previous is { } previous) samples.Add(new(nodeId, previous));
            samples.Add(new(nodeId, pair.Latest));
        }

        if (includeLocal)
        {
            Volatile.Write(ref _localDisk, _hardware.ReadDiskCapacity());
            if (_hardware.GetSnapshot() is { } snapshot && DateTimeOffset.UtcNow - snapshot.Timestamp < TimeSpan.FromSeconds(10))
                samples.Add(new(snapshot.NodeId, NodeHistorySample.Capture(snapshot, snapshot.Timestamp, LocalDisk)));
        }

        if (includeLocal || samples.Count > 0) _store.Write(samples, DateTimeOffset.UtcNow);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _worker;
        _stop.Dispose();
        try { Flush(includeLocal: false); }
        catch (SqliteException error) { _log($"[Nodes] Last hardware history batch could not be saved: {error.Message}"); }
    }
}
