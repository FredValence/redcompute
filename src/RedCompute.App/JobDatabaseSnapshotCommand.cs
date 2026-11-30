using System.IO;
using System.Text;
using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.Core.Storage;

namespace RedCompute.App;

/// <summary>Captures job history after the source host has stopped, without starting its relay or providers.</summary>
internal static class JobDatabaseSnapshotCommand
{
    internal const string Argument = "--snapshot-job-database";

    internal static bool IsInvocation(string[] args) => args.Contains(Argument, StringComparer.Ordinal);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine($"Use {Argument} on its own.");
            return 1;
        }

        if (HostInstance.TryEnter(HostInstance.RedComputeName) is null)
        {
            Console.Error.WriteLine("RedCompute is running. Stop it before capturing the offline snapshot.");
            return RedComputeHost.SecondInstanceExitCode;
        }

        Console.OutputEncoding = Encoding.UTF8;
        return await WriteAsync(new JobDatabaseSnapshotService(ComputeStorage.Current), Console.Out, Console.Error);
    }

    internal static async Task<int> WriteAsync(JobDatabaseSnapshotService snapshots, TextWriter output, TextWriter error)
    {
        try
        {
            var snapshot = await snapshots.TryCreateAsync();
            if (snapshot is null)
            {
                await error.WriteLineAsync("A job database snapshot is already running.");
                return 1;
            }

            await output.WriteLineAsync(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return 0;
        }
        catch (JobDatabaseSnapshotException ex)
        {
            await error.WriteLineAsync(ex.Message);
            return 1;
        }
    }
}
