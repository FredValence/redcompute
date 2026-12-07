namespace RedCompute.Plugin.VoicePipeline;

// The asynchronous part (outside the unsafe context): the negotiation of the SDP.
internal sealed partial class WebRtcPeer
{
    public async Task<string> NegotiateAsync(string offerSdp, CancellationToken ct)
    {
        CreateAndApplyOffer(offerSdp);
        await WaitAsync(_gathered.Task, TimeSpan.FromSeconds(10), "ICE gathering took too long", ct).ConfigureAwait(false);
        try { await WaitAsync(_trackReady.Task, TimeSpan.FromSeconds(3), "no Opus audio track", ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new ArgumentException("the SDP offer has no Opus audio track", nameof(offerSdp)); }
        return ReadAnswer();
    }

    private static async Task WaitAsync(Task task, TimeSpan timeout, string message, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        if (await Task.WhenAny(task, delay).ConfigureAwait(false) != task)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(message);
        }
        await task.ConfigureAwait(false);
    }
}
