using System.Globalization;
using System.Net;

namespace Streaik.Client;

internal static class GatewayChatRetry
{
    private const string Checkpoint = "streaik-retry-token";
    internal const string ShouldRetry = "x-should-retry";

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage template, bool checkpoint,
        Action<HttpStatusCode?>? onWait, CancellationToken token)
    {
        var body = await template.Content!.ReadAsByteArrayAsync(token);
        var remaining = 65_000d;
        string? retryToken = checkpoint ? "1" : null;
        for (var retries = 0; ; retries++)
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(template.Method, template.RequestUri) { Content = new ByteArrayContent(body) };
            foreach (var header in template.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var header in template.Content.Headers) request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (retryToken is not null)
            {
                request.Headers.Remove(Checkpoint);
                request.Headers.TryAddWithoutValidation(Checkpoint, retryToken);
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var status = response.StatusCode;
            if (retries == 3 || status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                || Header(response, ShouldRetry) != "true") return response;

            var delay = Delay(response, retries);
            if (delay > remaining) return response;
            if (checkpoint)
            {
                if (Header(response, Checkpoint) is not { Length: > 0 } next) return response;
                retryToken = next;
            }
            response.Dispose();
            remaining -= delay;
            onWait?.Invoke(status);
            try { await Task.Delay(TimeSpan.FromMilliseconds(delay), token); }
            finally { onWait?.Invoke(null); }
        }
    }

    internal static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) && values.Take(2).ToArray() is [var value] ? value.Trim() : null;

    private static double Delay(HttpResponseMessage response, int retry)
    {
        if (Number(Header(response, "retry-after-ms")) is { } milliseconds) return milliseconds;
        if (Number(Header(response, "Retry-After")) is { } seconds) return seconds * 1_000;
        if (response.Headers.RetryAfter?.Date is { } date) return Math.Ceiling(Math.Max(0, (date - DateTimeOffset.UtcNow).TotalMilliseconds));
        return (1_000 << retry) + Random.Shared.Next(250);

        static double? Number(string? value) => value is { Length: > 0 } && value.All(char.IsAsciiDigit)
            && double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
