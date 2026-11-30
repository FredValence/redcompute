using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Plugin.Antigravity;

/// <summary>One ACP stdio connection. Client requests never block the stdout reader.</summary>
internal sealed class AcpConnection : IDisposable
{
    private readonly IHostProcess _process;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
    private int _nextId;
    private int _disposed;

    internal AcpConnection(IHostProcess process)
    {
        _process = process;
        _closed = _lifetime.Token;
    }

    internal int ProcessId => _process.Id;
    internal long ProcessStarted => _process.CreatedUtcTicks;
    internal Action<JsonElement>? Notification { get; set; }
    internal Func<string, JsonElement, Task>? AgentRequest { get; set; }
    internal Action? Disconnected { get; set; }

    internal void Start()
    {
        _ = Task.Run(ReadAsync);
        // ACP can log vendor details on stderr, including prompt or credential errors.
        _ = Task.Run(async () =>
        {
            try
            {
                while (await _process.StandardError.ReadLineAsync(_closed) is not null) { }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        });
    }

    internal async Task<JsonElement> RequestAsync(string method, object parameters,
        CancellationToken ct = default, TaskCompletionSource? submitted = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
            submitted?.TrySetResult();
            return await response.Task.WaitAsync(ct);
        }
        catch (Exception ex)
        {
            submitted?.TrySetException(ex);
            throw;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal Task NotifyAsync(string method, object parameters)
        => WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, _closed);

    internal Task ReplyAsync(JsonElement id, object result)
        => WriteAsync(new { jsonrpc = "2.0", id, result }, _closed);

    internal Task RefuseAsync(JsonElement id)
        => WriteAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "ACP client method unavailable" } }, _closed);

    private async Task WriteAsync(object packet, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed);
        await _write.WaitAsync(linked.Token);
        try
        {
            var writer = _process.StandardInput;
            await writer.WriteLineAsync(JsonSerializer.Serialize(packet).AsMemory(), linked.Token);
            await writer.FlushAsync(linked.Token);
        }
        finally { _write.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync(_closed) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var packet = doc.RootElement;
                if (packet.TryGetProperty("method", out var method))
                {
                    var name = method.GetString() ?? "";
                    if (packet.TryGetProperty("id", out var requestId))
                    {
                        if (AgentRequest is { } request) await request(name, packet.Clone());
                        else await RefuseAsync(requestId.Clone());
                    }
                    else if (name == "session/update" && packet.TryGetProperty("params", out var update))
                        Notification?.Invoke(update);
                    continue;
                }

                if (!packet.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt32(out var number) || !_pending.TryGetValue(number, out var response))
                    continue;
                if (packet.TryGetProperty("error", out var error))
                    response.TrySetException(new AcpException(error.Integer("code") ?? 0));
                else if (packet.TryGetProperty("result", out var result))
                    response.TrySetResult(result.Clone());
                else
                    response.TrySetException(new IOException("Antigravity sent an invalid ACP response."));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or JsonException) { }
        finally
        {
            foreach (var response in _pending.Values)
                response.TrySetException(new IOException("Antigravity ACP disconnected."));
            if (!_closed.IsCancellationRequested) Disconnected?.Invoke();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally
        {
            _process.Dispose();
            _lifetime.Dispose();
        }
    }
}

internal sealed class AcpException(int code) : IOException($"Antigravity ACP rejected the request (code {code}).")
{
    internal int Code { get; } = code;
}

internal static class AcpJson
{
    internal static JsonElement Field(this JsonElement value, string key)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    internal static string? Text(this JsonElement value, string key)
        => value.Field(key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    internal static int? Integer(this JsonElement value, string key)
        => value.Field(key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : null;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string key)
        => value.Field(key) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Cast<JsonElement>() : [];

    internal static string? Raw(this JsonElement value, string key)
        => value.Field(key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } field
            ? field.GetRawText() : null;
}
