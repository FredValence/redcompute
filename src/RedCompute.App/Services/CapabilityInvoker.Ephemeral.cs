using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using RedCompute.App.Api;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

/// <summary>
/// The ephemeral mode: <c>stt</c> and <c>tts</c> called on behalf of an open voice session, leaving nothing of the
/// content anywhere. It never goes through <c>CreateJob</c> for the call itself, so there is no <c>Jobs</c>,
/// <c>JobEvents</c> or <c>JobOutbox</c> row with an input or a result, no output file, and nothing for the
/// RedLeaf projection. It never calls the log. It never carries a message of an exception or of the backend's error
/// body: what it reports is a code from <see cref="EphemeralErrorCodes"/>. What remains is one aggregate trace job per
/// session and capability: the provider, the number of calls, errors by code, durations and sizes.
/// </summary>
public sealed partial class CapabilityInvoker : IVoiceCapabilityCalls
{
    private static readonly HashSet<string> EphemeralCapabilities = new(StringComparer.Ordinal) { "stt", "tts" };

    private readonly ConcurrentDictionary<(string Session, string Capability), EphemeralTrace> _traces = new();
    private readonly object _traceGate = new();

    /// <summary>How long ending a session waits for its cancelled calls to finish counting.</summary>
    private static readonly TimeSpan InFlightGrace = TimeSpan.FromSeconds(2);
    private IVoiceCallAuthority? _voice;

    /// <summary>
    /// Connects the invoker to the voice sessions that may make ephemeral calls. Called when the coordinator exists,
    /// which is after the plugins were built, hence resolved at the time of a call.
    /// </summary>
    public void AttachVoiceAuthority(IVoiceCallAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        var previous = Interlocked.Exchange(ref _voice, authority);
        if (previous is not null) previous.SessionEnded -= OnSessionEnded;
        authority.SessionEnded += OnSessionEnded;
    }

    public async Task<EphemeralResult> InvokeEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var (call, refusal) = await BeginEphemeralAsync(invocation, ct);
        if (call is null) return new EphemeralResult { ErrorCode = refusal };
        string? error = null;
        long inputBytes = call.Json.Length, outputBytes = 0;
        TimeSpan? firstByte = null;
        try
        {
            using var response = await StreamingProxy.PostJsonForResponseAsync(call.Url, call.Path, call.Json, call.Client, call.Token);
            firstByte = started.Elapsed;
            if (!response.IsSuccessStatusCode)
            {
                error = EphemeralErrorCodes.BackendError;
                return new EphemeralResult { ErrorCode = error, Metrics = Metrics() };
            }
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "audio/wav";
            var data = await response.Content.ReadAsByteArrayAsync(call.Token);
            outputBytes = data.Length;
            return new EphemeralResult { ContentType = contentType, Data = data, Metrics = Metrics() };
        }
        catch (Exception ex)
        {
            error = CodeFor(ex);
            return new EphemeralResult { ErrorCode = error, Metrics = Metrics() };
        }
        finally
        {
            call.Trace.Record(error, started.Elapsed, firstByte, inputBytes, outputBytes);
            call.Dispose();
        }

        EphemeralMetrics Metrics() => new(started.Elapsed, firstByte, inputBytes, outputBytes);
    }

    public async Task<EphemeralStream> InvokeEphemeralStreamAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var (call, refusal) = await BeginEphemeralAsync(invocation, ct);
        if (call is null) return new EphemeralStream { ErrorCode = refusal };
        HttpResponseMessage? response = null;
        try
        {
            response = await StreamingProxy.PostJsonForResponseAsync(call.Url, call.Path, call.Json, call.Client, call.Token);
            if (!response.IsSuccessStatusCode)
            {
                call.Trace.Record(EphemeralErrorCodes.BackendError, started.Elapsed, started.Elapsed, call.Json.Length, 0);
                response.Dispose();
                call.Dispose();
                return new EphemeralStream { ErrorCode = EphemeralErrorCodes.BackendError };
            }
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "audio/wav";
            var inner = await response.Content.ReadAsStreamAsync(call.Token);
            return new EphemeralStream
            {
                ContentType = contentType,
                Body = new EphemeralBodyStream(inner, response, call, started, response.Content.Headers.ContentLength),
            };
        }
        catch (Exception ex)
        {
            var error = CodeFor(ex);
            call.Trace.Record(error, started.Elapsed, null, call.Json.Length, 0);
            response?.Dispose();
            call.Dispose();
            return new EphemeralStream { ErrorCode = error };
        }
    }

    // ---- gate ---------------------------------------------------------------------------------------------

    private async Task<(EphemeralCall? Call, string? Refusal)> BeginEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (invocation.CapabilitySlug is null || !EphemeralCapabilities.Contains(invocation.CapabilitySlug))
            return (null, EphemeralErrorCodes.CapabilityNotAllowed);
        if (_voice?.Authorize(invocation.Authorization) is not { } grant)
            return (null, EphemeralErrorCodes.SessionNotAuthorized);

        // The same checks as /{slug}/generate, with the provider named exactly instead of chosen from a request.
        if (_registry is null) return (null, EphemeralErrorCodes.ProviderNotFound);
        if (CapabilityPreflight.FindEntry(_registry, invocation.CapabilitySlug, out var entry) is { } unavailable)
            return (null, unavailable.Code == "capability_sleeping"
                ? EphemeralErrorCodes.ProviderNotRunning : EphemeralErrorCodes.ProviderNotFound);
        if (CapabilityPreflight.FindProviderByReference(entry!, invocation.ProviderName) is not { } provider)
            return (null, EphemeralErrorCodes.ProviderNotFound);
        if (provider is not IPluginProvider { IsProxy: true } plugin)
            return (null, EphemeralErrorCodes.ProviderNotSupported);

        var body = new Dictionary<string, object?>(invocation.Parameters);
        if (CapabilityPreflight.Validate(provider, body).Count > 0)
            return (null, EphemeralErrorCodes.ValidationFailed);

        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, grant.SessionToken);
        EphemeralTrace? trace = null;
        try
        {
            // A proxy provider with no backend to reach is a provider that is not running (it has no address
            // while it is stopped), not one that cannot be called: admission comes before the address.
            if (await CapabilityPreflight.AdmitAsync(_registry, provider, linked.Token) != BackendStatus.Running
                || provider.GetProxyTargetUrl() is not { } url)
            {
                linked.Dispose();
                return (null, EphemeralErrorCodes.ProviderNotRunning);
            }

            try { trace = TraceFor(grant, invocation.CapabilitySlug, provider.Name); }
            catch (OperationCanceledException)
            {
                linked.Dispose();
                return (null, EphemeralErrorCodes.Cancelled);
            }
            catch (Exception)
            {
                linked.Dispose();
                return (null, EphemeralErrorCodes.TraceUnavailable);
            }

            trace.Begin();
            body = plugin.TransformParameters(body);
            // The preparation can load a voice; whatever it answers, only that it failed is kept.
            if (await plugin.PrepareAsync(body, url, linked.Token) != null)
            {
                trace.Record(EphemeralErrorCodes.PrepareFailed, TimeSpan.Zero, null, 0, 0);
                linked.Dispose();
                return (null, EphemeralErrorCodes.PrepareFailed);
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(body);
            return (new EphemeralCall(trace, url, plugin.ProxyGeneratePath, json, (provider as IServiceProxyClient)?.ProxyClient, linked), null);
        }
        catch (Exception ex)
        {
            // A call that began and did not reach the backend still ends, so its session's trace can count it.
            trace?.Record(CodeFor(ex), TimeSpan.Zero, null, 0, 0);
            linked.Dispose();
            return (null, CodeFor(ex));
        }
    }

    private static string CodeFor(Exception ex) => ex switch
    {
        OperationCanceledException => EphemeralErrorCodes.Cancelled,
        HttpRequestException => EphemeralErrorCodes.BackendUnavailable,
        _ => EphemeralErrorCodes.InternalError,
    };

    private sealed class EphemeralCall(EphemeralTrace trace, string url, string path, byte[] json, HttpClient? client,
        CancellationTokenSource linked) : IDisposable
    {
        public EphemeralTrace Trace { get; } = trace;
        public string Url { get; } = url;
        public string Path { get; } = path;
        public byte[] Json { get; } = json;
        public HttpClient? Client { get; } = client;
        public CancellationToken Token => linked.Token;
        public void Dispose() => linked.Dispose();
    }

    // ---- the aggregate trace ------------------------------------------------------------------------------

    private EphemeralTrace TraceFor(VoiceCallGrant grant, string capability, string providerName)
    {
        var key = (grant.SessionId, capability);
        if (_traces.TryGetValue(key, out var existing)) return existing;
        lock (_traceGate)
        {
            if (_traces.TryGetValue(key, out existing)) return existing;
            // The session can have ended since the call was authorized. Its end cancels the token before it announces
            // itself, and OnSessionEnded takes this same lock: a trace created here is therefore either refused (the
            // token is already cancelled) or finished by OnSessionEnded. It is never left running.
            grant.SessionToken.ThrowIfCancellationRequested();
            // The one job a voice session leaves per capability: no input, and a result of numbers only.
            var provenance = grant.Provenance with
            {
                Trace = grant.Provenance.Trace with { CorrelationId = grant.SessionId },
            };
            var job = _jobs.CreateJob(new JobSubmission(capability, providerName, "{}", provenance,
                Name: $"voice session {grant.SessionId} {capability} (aggregate, no content)"));
            _jobs.StartInvocation(job.Id, provenance);
            var trace = new EphemeralTrace(job.Id, providerName);
            _traces[key] = trace;
            return trace;
        }
    }

    private void OnSessionEnded(string sessionId)
    {
        List<(string Capability, EphemeralTrace Trace)> ended = [];
        lock (_traceGate)
        {
            foreach (var key in _traces.Keys.Where(k => k.Session == sessionId).ToList())
                if (_traces.TryRemove(key, out var trace)) ended.Add((key.Capability, trace));
        }
        foreach (var (capability, trace) in ended)
        {
            // The calls this end has just cancelled are still unwinding. Give them a moment to count themselves, so
            // the trace says cancelled and not nothing; a call that is stuck is reported as still running instead.
            trace.WaitForCalls(InFlightGrace);
            try { _jobs.TryMarkCompletedUnlessCancelled(trace.JobId, resultJson: trace.ToJson()); }
            catch (Exception ex) { _log($"[Voice] Closing the {capability} trace of {sessionId}: {ex.GetType().Name}", null); }
        }
    }

    /// <summary>Counters of one session's calls to one capability. Numbers and codes, never content.</summary>
    private sealed class EphemeralTrace(Guid jobId, string provider)
    {
        private readonly object _gate = new();
        private readonly SortedDictionary<string, int> _errors = new(StringComparer.Ordinal);
        private int _calls;
        private double _durationMs, _maxDurationMs, _firstByteMs;
        private int _firstBytes;
        private long _inputBytes, _outputBytes;

        public Guid JobId { get; } = jobId;

        private int _inFlight;

        /// <summary>A call has passed the gate and will report itself with <see cref="Record"/> exactly once.</summary>
        public void Begin()
        {
            lock (_gate) _inFlight++;
        }

        /// <summary>Waits, up to <paramref name="grace"/>, until every call that began has been recorded.</summary>
        public void WaitForCalls(TimeSpan grace)
        {
            var deadline = DateTime.UtcNow + grace;
            lock (_gate)
                while (_inFlight > 0)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left)) return;
                }
        }

        public void Record(string? errorCode, TimeSpan duration, TimeSpan? firstByte, long inputBytes, long outputBytes)
        {
            lock (_gate)
            {
                _calls++;
                if (_inFlight > 0) _inFlight--;
                Monitor.PulseAll(_gate);
                if (errorCode is not null) _errors[errorCode] = _errors.GetValueOrDefault(errorCode) + 1;
                _durationMs += duration.TotalMilliseconds;
                _maxDurationMs = Math.Max(_maxDurationMs, duration.TotalMilliseconds);
                if (firstByte is { } fb) { _firstByteMs += fb.TotalMilliseconds; _firstBytes++; }
                _inputBytes += inputBytes;
                _outputBytes += outputBytes;
            }
        }

        public string ToJson()
        {
            lock (_gate)
                return JsonSerializer.Serialize(new
                {
                    ephemeral = true,
                    provider,
                    calls = _calls,
                    callsStillRunning = _inFlight,
                    errors = _errors,
                    durationMsTotal = Math.Round(_durationMs),
                    durationMsMax = Math.Round(_maxDurationMs),
                    firstByteMsTotal = Math.Round(_firstByteMs),
                    firstByteCount = _firstBytes,
                    inputBytes = _inputBytes,
                    outputBytes = _outputBytes,
                });
        }
    }

    // ---- the streamed body --------------------------------------------------------------------------------

    /// <summary>
    /// The backend's response body, read as it arrives. It ends the call with its trace once: when the body is
    /// complete (its end, or the announced length reached), on a failure, or when the reader lets go early
    /// (a barge-in, counted as cancelled).
    /// <para>
    /// Prefer the asynchronous read: the voice session ending cuts a pending asynchronous read. The synchronous
    /// <see cref="Read(Span{byte})"/> reads straight from the response without a task and does not observe that cut.
    /// </para>
    /// </summary>
    private sealed class EphemeralBodyStream(Stream inner, HttpResponseMessage response, EphemeralCall call, Stopwatch started,
        long? expectedLength) : Stream
    {
        private long _bytes;
        private TimeSpan? _firstByte;
        private int _finished;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return Counted(inner.Read(buffer));
            }
            catch (Exception ex)
            {
                throw Failed(ex);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, call.Token);
                return Counted(await inner.ReadAsync(buffer, linked.Token));
            }
            catch (Exception ex)
            {
                throw Failed(ex);
            }
        }

        private int Counted(int read)
        {
            if (read == 0) Finish(null);
            else
            {
                _firstByte ??= started.Elapsed;
                _bytes += read;
                // A reader that knows the length and stops there never sees the end of the stream: the call is done.
                if (expectedLength is { } expected && _bytes >= expected) Finish(null);
            }
            return read;
        }

        private Exception Failed(Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Finish(EphemeralErrorCodes.Cancelled);
                return ex;
            }
            // The backend's or the transport's own text is not passed on.
            Finish(CodeFor(ex));
            return new IOException("The stream ended unexpectedly.");
        }

        private void Finish(string? error)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            call.Trace.Record(error, started.Elapsed, _firstByte, call.Json.Length, _bytes);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Let go before the body is complete: the reader cut the call.
                Finish(EphemeralErrorCodes.Cancelled);
                inner.Dispose();
                response.Dispose();
                call.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            return ValueTask.CompletedTask;
        }
    }
}
