namespace Streaik.Client;

public static class VideoPolling
{
    public static async Task<VideoResult> WaitAsync(Func<CancellationToken, Task<VideoResult>> check, Action<bool> retrying,
        CancellationToken token, TimeSpan? interval = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            VideoResult? result = null;
            try { result = await check(token); }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or ObjectDisposedException
                || error is OperationCanceledException && !token.IsCancellationRequested) { }
            token.ThrowIfCancellationRequested();
            if (result is { Pending: false } or { WaitingForAction: true }) return result;
            retrying(result is null);
            // Start the delay after the status request settles; never overlap checks for an operation.
            await Task.Delay(result?.PollAfter ?? interval ?? TimeSpan.FromSeconds(10), token);
        }
    }
}
