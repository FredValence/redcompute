using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace RedCompute.App.Api;

public static class StreamingProxy
{
    /// <summary>
    /// For a provider that is not an <see cref="RedCompute.PluginSdk.IServiceProxyClient"/>; one that is
    /// passes its own client, over its host's handler (design 3.3).
    /// </summary>
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    public static async Task ForwardAsync(HttpContext ctx, string baseUrl, Dictionary<string, object?> body, Action<string, Guid?> log,
        HttpClient? client = null)
    {
        var targetUrl = baseUrl.TrimEnd('/') + ctx.Request.Path;
        var json = JsonSerializer.Serialize(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, targetUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        CopyHeaders(ctx.Request, request);

        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);

        ctx.Response.StatusCode = (int)response.StatusCode;
        ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";

        if (response.Content.Headers.ContentLength.HasValue)
            ctx.Response.ContentLength = response.Content.Headers.ContentLength.Value;

        await using var stream = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    public static async Task ForwardToPathAsync(HttpContext ctx, string baseUrl, string path, Dictionary<string, object?> body, Action<string, Guid?> log,
        HttpClient? client = null)
    {
        var (data, contentType) = await FetchFromPathAsync(ctx, baseUrl, path, body, client);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength = data.Length;
        data.Position = 0;
        await data.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    public static Task<(MemoryStream Data, string ContentType)> FetchFromPathAsync(HttpContext ctx, string baseUrl, string path, Dictionary<string, object?> body,
        HttpClient? client = null)
        => FetchFromPathAsync(ForwardedHeaders(ctx.Request), baseUrl, path, body, client, ctx.RequestAborted);

    /// <summary>
    /// The request without an <see cref="HttpContext"/>: the headers to forward and the cancellation come from the caller.
    /// </summary>
    public static async Task<(MemoryStream Data, string ContentType)> FetchFromPathAsync(
        IEnumerable<KeyValuePair<string, string[]>> forwardedHeaders, string baseUrl, string path, Dictionary<string, object?> body,
        HttpClient? client, CancellationToken ct)
    {
        var targetUrl = baseUrl.TrimEnd('/') + path;
        var json = JsonSerializer.Serialize(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, targetUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        foreach (var header in forwardedHeaders)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);

        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Backend returned {(int)response.StatusCode}: {errorBody}");
        }

        var contentType = response.Content.Headers.ContentType?.ToString() ?? "audio/wav";
        var ms = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(ms, ct);
        return (ms, contentType);
    }

    /// <summary>
    /// Posts a JSON body and returns the response once its headers are in, body unread, whatever the status. The
    /// caller owns the response. Nothing of the request or the response is logged or put in an exception here.
    /// </summary>
    public static async Task<HttpResponseMessage> PostJsonForResponseAsync(string baseUrl, string path, ReadOnlyMemory<byte> json,
        HttpClient? client, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path)
        {
            Content = new ReadOnlyMemoryContent(json),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public static async Task ForwardRawAsync(HttpContext ctx, string baseUrl, string? path, Action<string, Guid?> log,
        HttpClient? client = null)
    {
        var targetUrl = baseUrl.TrimEnd('/') + "/" + (path ?? "");
        if (ctx.Request.QueryString.HasValue)
            targetUrl += ctx.Request.QueryString.Value;

        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), targetUrl);

        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            request.Content = new StreamContent(ctx.Request.Body);
            if (ctx.Request.ContentType != null)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", ctx.Request.ContentType);
        }

        CopyHeaders(ctx.Request, request);

        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);

        ctx.Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Content.Headers)
        {
            ctx.Response.Headers.TryAdd(header.Key, header.Value.ToArray());
        }
        ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";

        await using var stream = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static void CopyHeaders(HttpRequest source, HttpRequestMessage target)
    {
        foreach (var header in ForwardedHeaders(source))
            target.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    /// <summary>The <c>X-*</c> headers of a request, the only ones a backend sees.</summary>
    internal static IEnumerable<KeyValuePair<string, string[]>> ForwardedHeaders(HttpRequest source)
        => source.Headers
            .Where(header => header.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase))
            .Select(header => new KeyValuePair<string, string[]>(header.Key, header.Value.ToArray()!));
}
