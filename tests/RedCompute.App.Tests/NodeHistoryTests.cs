using System.IO;
using Microsoft.Data.Sqlite;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Hardware;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class NodeHistoryTests
{
    [Fact]
    public void KeepsOnePointPerNodeMinuteAndPrunesOtherNodesToo()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
            var store = new NodeHistoryStore(path);
            const int day = 24 * 60 * 60;
            NodeHistorySample Point(int age, double value) =>
                new(now.AddSeconds(-age).ToUnixTimeSeconds(), value, null, null, null, null, null);
            store.Write([
                new("local", Point(119, 20)),
                new("local", Point(62, 50)),
                new("local", Point(78, 30)),
                new("local", Point(day + 30, 25)),
                new("offline", Point(day * 6, 70)),
            ], now);

            Assert.Equal(new double?[] { 50 }, store.Read("local", day, null, now).Samples.Select(point => point.CpuPercent));
            Assert.Equal(new double?[] { 25, 50 },
                new NodeHistoryStore(path).Read("local", NodeHistoryStore.RetentionSeconds, null, now)
                    .Samples.Select(point => point.CpuPercent));
            Assert.Empty(store.Read("local", day, Point(62, 50).At, now).Samples);
            Assert.Equal(70d, Assert.Single(store.Read("offline", NodeHistoryStore.RetentionSeconds, null, now).Samples).CpuPercent);

            var later = now.AddDays(2);
            store.Write([], later);
            Assert.Empty(store.Read("offline", NodeHistoryStore.RetentionSeconds, null, later).Samples);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 2 }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM node_history WHERE node_id = 'offline';";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        finally
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 2 }.ToString());
            SqliteConnection.ClearPool(db);
            File.Delete(path);
        }
    }

    [Fact]
    public void CaptureKeepsUnavailableMetricsDistinctFromZero()
    {
        var snapshot = new HardwareSnapshot
        {
            Cpu = new CpuInfo { CoreCount = 8, UsageAvailable = false },
            Ram = new RamInfo { TotalBytes = 600, UsedBytes = 0 },
            Gpus =
            [
                new GpuInfo { UtilizationPercent = 0 },
                new GpuInfo { UtilizationPercent = 100, UtilizationAvailable = false },
            ],
        };
        var sample = NodeHistorySample.Capture(snapshot, DateTimeOffset.UtcNow, new DiskCapacity(400, 300));
        Assert.Null(sample.CpuPercent);
        Assert.Equal(0UL, sample.RamUsedBytes);
        Assert.Equal(0d, sample.GpuPercent);
        Assert.Equal(100UL, sample.DiskUsedBytes);
        Assert.Equal(400UL, sample.DiskTotalBytes);
        snapshot.Gpus.Clear();
        Assert.Null(NodeHistorySample.Capture(snapshot, DateTimeOffset.UtcNow, null).GpuPercent);
    }
}
