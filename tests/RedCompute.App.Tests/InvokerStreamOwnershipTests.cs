using System.Text;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// The invocation owns the delivered bytes on both paths: the delivery callback only reads them, and they are
/// disposed once it returns or throws, whether it read them or not.
/// </summary>
public sealed class InvokerStreamOwnershipTests
{
    [Fact]
    public async Task Direct_path_disposes_the_delivered_stream_after_the_callback()
    {
        await using var h = await GenerateHarness.StartAsync();
        var produced = new MemoryStream(Encoding.ASCII.GetBytes("direct-bytes"));
        h.Scripted.Script = (_, _) => Task.FromResult<JobResult?>(new JobResult
        {
            Success = true, OutputStream = produced, ContentType = "application/octet-stream",
        });
        var (outcome, seen, readable) = await InvokeAsync(h, h.Scripted, "image-gen", deliverThrows: false);

        Assert.Equal(CapabilityOutcomeKind.Delivered, outcome.Kind);
        Assert.Equal("direct-bytes", seen);
        Assert.True(readable);
        Assert.False(produced.CanRead);
    }

    [Fact]
    public async Task Proxy_path_disposes_the_delivered_stream_after_the_callback()
    {
        await using var h = await GenerateHarness.StartAsync();
        Stream? delivered = null;
        var (outcome, seen, readable) = await InvokeAsync(h, h.Proxy, "tts", deliverThrows: false, s => delivered = s);

        Assert.Equal(CapabilityOutcomeKind.Delivered, outcome.Kind);
        Assert.Equal(Encoding.ASCII.GetString(FakeBackend.DefaultBody), seen);
        Assert.True(readable);
        Assert.NotNull(delivered);
        Assert.False(delivered!.CanRead);
    }

    [Fact]
    public async Task Proxy_path_disposes_the_stream_when_the_callback_throws()
    {
        await using var h = await GenerateHarness.StartAsync();
        Stream? delivered = null;

        await Assert.ThrowsAsync<IOException>(() => InvokeAsync(h, h.Proxy, "tts", deliverThrows: true, s => delivered = s));

        Assert.NotNull(delivered);
        Assert.False(delivered!.CanRead);
    }

    private static async Task<(CapabilityOutcome Outcome, string Seen, bool Readable)> InvokeAsync(
        GenerateHarness h, IBackendProvider provider, string slug, bool deliverThrows, Action<Stream>? capture = null)
    {
        var outputs = Path.Combine(h.Folder, "ownership-outputs");
        Directory.CreateDirectory(outputs);
        var invoker = new CapabilityInvoker(h.Jobs, (_, _) => { }, outputs,
            (jobId, data, contentType) => GenericCapabilityEndpoints.StoreOutput(outputs, jobId, data, contentType));
        var seen = "";
        var readable = false;
        var outcome = await invoker.InvokeAsync(new CapabilityInvocation
        {
            CapabilitySlug = slug,
            Provider = provider,
            Parameters = slug == "tts" ? new() { ["text"] = "hello", ["voice"] = "Serena" } : new() { ["prompt"] = "p" },
            Provenance = Provenance(),
            Deliver = async payload =>
            {
                capture?.Invoke(payload.Data);
                if (deliverThrows) throw new IOException("caller went away");
                readable = payload.Data.CanRead;
                using var reader = new StreamReader(payload.Data, Encoding.ASCII, leaveOpen: true);
                seen = await reader.ReadToEndAsync();
            },
        }, CancellationToken.None);
        return (outcome, seen, readable);
    }

    private static JobProvenance Provenance() => new(
        JobProvenance.CurrentSchemaVersion,
        new JobOrigin("redleaf", new JobAppReference("app", "nova", null, "Nova"), new JobEntrypoint("http", "/generate", "POST")),
        new JobActor("agent", "Nova", EntityId: "agent-1"),
        new JobBeneficiary("user", "user-1", "Test user"),
        [],
        new JobTrace(), JobProvenanceAssurance.Verified, DateTimeOffset.UtcNow);
}
