using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using RedCompute.App.Services;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>The parts of <see cref="AssetHomeDeployGuard"/>: the stage marker, RedLeaf's node-homes answer, the fence, the decision.</summary>
public sealed class AssetHomeDeployGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-asset-home-guard-" + Guid.NewGuid().ToString("N"));

    public AssetHomeDeployGuardTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>A guard for a coordinator whose deploy path a test never takes: every part fails, so it would refuse.</summary>
    internal static AssetHomeDeployGuard Unused() => new(
        _ => throw new InvalidOperationException("not used"),
        _ => throw new InvalidOperationException("not used"),
        () => throw new InvalidOperationException("not used"),
        _ => { });

    internal const string CompatibleMarker = """{"schemaVersion":1,"capabilities":["asset-home-node.v1"]}""";

    public static TheoryData<string> IncompatibleMarkers => new()
    {
        "",
        "not json",
        "[]",
        "null",
        """{"schemaVersion":2,"capabilities":["asset-home-node.v1"]}""",
        """{"schemaVersion":"1","capabilities":["asset-home-node.v1"]}""",
        """{"schemaVersion":1.5,"capabilities":["asset-home-node.v1"]}""",
        """{"capabilities":["asset-home-node.v1"]}""",
        """{"schemaVersion":1}""",
        """{"schemaVersion":1,"capabilities":"asset-home-node.v1"}""",
        """{"schemaVersion":1,"capabilities":["Asset-Home-Node.v1"]}""",
        """{"schemaVersion":1,"capabilities":["asset-home-node.v1 "]}""",
        """{"schemaVersion":1,"capabilities":["asset-home-node.v2"]}""",
        """{"schemaVersion":1,"capabilities":[["asset-home-node.v1"]]}""",
        """{"schemaVersion":1,"capabilities":[]}""",
    };

    [Fact]
    public void A_stage_with_the_marker_is_compatible()
    {
        File.WriteAllText(Path.Combine(_root, AssetHomeDeployGuard.MarkerFileName),
            """{"schemaVersion":1,"capabilities":["something-else","asset-home-node.v1"]}""");
        Assert.True(AssetHomeDeployGuard.StageIsCompatible(_root));
    }

    [Fact]
    public void A_stage_without_the_marker_or_missing_altogether_is_incompatible()
    {
        Assert.False(AssetHomeDeployGuard.StageIsCompatible(_root));
        Assert.False(AssetHomeDeployGuard.StageIsCompatible(Path.Combine(_root, "missing")));
    }

    [Theory]
    [MemberData(nameof(IncompatibleMarkers))]
    public void A_malformed_or_other_schema_marker_is_incompatible(string marker)
    {
        File.WriteAllText(Path.Combine(_root, AssetHomeDeployGuard.MarkerFileName), marker);
        Assert.False(AssetHomeDeployGuard.StageIsCompatible(_root));
    }

    [Fact]
    public void An_oversized_marker_is_incompatible()
    {
        var padded = CompatibleMarker[..^1] + ",\"pad\":\"" + new string('x', 70 * 1024) + "\"}";
        File.WriteAllText(Path.Combine(_root, AssetHomeDeployGuard.MarkerFileName), padded);
        Assert.False(AssetHomeDeployGuard.StageIsCompatible(_root));
    }

    [Fact]
    public void The_fence_or_its_backup_is_present_even_unreadable()
    {
        var update = Path.Combine(_root, "update");
        Assert.False(AssetHomeDeployGuard.FencePresent(update));
        Directory.CreateDirectory(update);
        Assert.False(AssetHomeDeployGuard.FencePresent(update));
        File.WriteAllText(Path.Combine(update, "asset-home-fence.json.tmp"), "{}");
        Assert.False(AssetHomeDeployGuard.FencePresent(update));

        File.WriteAllText(Path.Combine(update, "asset-home-fence.json.bak"), "garbage");
        Assert.True(AssetHomeDeployGuard.FencePresent(update));
        File.Delete(Path.Combine(update, "asset-home-fence.json.bak"));
        File.WriteAllText(Path.Combine(update, "asset-home-fence.json"), "");
        Assert.True(AssetHomeDeployGuard.FencePresent(update));
    }

    [Fact]
    public void The_development_update_directory_is_the_RedLeaf_anchor_update_folder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "RedLeaf", "update");
        Assert.Equal(expected, AssetHomeDeployGuard.DevelopmentUpdateDirectory());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"error":"asset_homes_unreadable"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"count":0,"assetIds":[]}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"assetIds":["a.png"]}""")]
    [InlineData(HttpStatusCode.OK, """{"count":-1,"assetIds":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"count":"1","assetIds":["a.png"]}""")]
    [InlineData(HttpStatusCode.OK, """{"count":1,"assetIds":"a.png"}""")]
    [InlineData(HttpStatusCode.OK, """{"count":1,"assetIds":[1]}""")]
    [InlineData(HttpStatusCode.OK, """{"count":0,"assetIds":["a.png"]}""")]
    public async Task Anything_but_a_well_formed_200_is_no_answer(HttpStatusCode status, string body)
    {
        var answer = await AssetHomeDeployGuard.ReadNodeHomesAsync(Client(_ => Reply(status, body)), CancellationToken.None);
        Assert.False(answer.Known);
    }

    [Fact]
    public async Task An_unreachable_RedLeaf_is_no_answer()
    {
        var answer = await AssetHomeDeployGuard.ReadNodeHomesAsync(
            Client(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")), CancellationToken.None);
        Assert.False(answer.Known);
        Assert.Contains("unreachable", answer.Unavailable);
    }

    [Fact]
    public async Task A_200_is_read_from_the_node_homes_route()
    {
        Uri? asked = null;
        var answer = await AssetHomeDeployGuard.ReadNodeHomesAsync(Client(request =>
        {
            asked = request.RequestUri;
            Assert.Equal(HttpMethod.Get, request.Method);
            return Reply(HttpStatusCode.OK, """{"count":2,"assetIds":["a.png","b.png"]}""");
        }), CancellationToken.None);

        Assert.Equal("/api/system/assets/node-homes", asked!.AbsolutePath);
        Assert.True(answer.Known);
        Assert.Equal(2, answer.Count);
        Assert.Equal(["a.png", "b.png"], answer.AssetIds);
    }

    [Fact]
    public async Task The_decision_follows_marker_then_rows_then_fence()
    {
        var log = new List<string>();
        var rowsAsked = 0;
        NodeHomesAnswer rows = NodeHomesAnswer.Of(1, ["a.png"]);
        var compatible = false;
        var fence = false;
        var guard = new AssetHomeDeployGuard(_ => compatible, _ => { rowsAsked++; return Task.FromResult(rows); }, () => fence, log.Add);

        Assert.Equal(AssetHomeDeployRefusal.IncompatibleBuild, (await guard.CheckAsync(_root, default))!.Code);

        compatible = true;
        Assert.Null(await guard.CheckAsync(_root, default));
        Assert.Equal(1, rowsAsked);

        compatible = false;
        rows = NodeHomesAnswer.Of(0, []);
        Assert.Null(await guard.CheckAsync(_root, default));

        rows = NodeHomesAnswer.Failed("HTTP 404");
        Assert.Null(await guard.CheckAsync(_root, default));
        Assert.Contains(log, line => line.Contains("could not be asked", StringComparison.Ordinal));
        fence = true;
        Assert.Equal(AssetHomeDeployRefusal.CheckUnavailable, (await guard.CheckAsync(_root, default))!.Code);

        // Every part that throws fails closed.
        var broken = new AssetHomeDeployGuard(_ => throw new IOException(), _ => throw new HttpRequestException(),
            () => throw new UnauthorizedAccessException(), log.Add);
        Assert.Equal(AssetHomeDeployRefusal.CheckUnavailable, (await broken.CheckAsync(_root, default))!.Code);
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer)
        => new(new Handler(answer)) { BaseAddress = new Uri("http://127.0.0.1:18804/") };

    private static HttpResponseMessage Reply(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer(request));
    }
}
