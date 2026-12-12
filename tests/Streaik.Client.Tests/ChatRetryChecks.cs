using System.Net;
using System.Text;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ChatRetryChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        const string checkpoint = "streaik-retry-token";
        var model = new CatalogItem("moonshot/agent/desk", "Kimi", null, ["moonshot"], "language");
        var chat = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Hello")] };
        var requests = new List<(string Body, string Checkpoint, string Key)>();
        var waits = new List<HttpStatusCode?>();
        var auth = 0;
        using (var http = new HttpClient(new FakeHandler(async (request, cancellation) =>
        {
            requests.Add((await request.Content!.ReadAsStringAsync(cancellation), request.Headers.GetValues(checkpoint).Single(),
                request.Headers.GetValues("X-Moonshot-Key").Single()));
            return requests.Count == 1 ? Limited(HttpStatusCode.TooManyRequests, "66", "0", "opaque")
                : new(HttpStatusCode.OK) { Content = new StringContent("data: {\"type\":\"text-delta\",\"delta\":\"Reply\"}\n\ndata: {\"type\":\"finish\"}\n\n", Encoding.UTF8, "text/event-stream") };
        })))
        {
            var api = new StreaikApi(http, new Uri("https://gateway.invalid/"), (request, _, _) =>
            {
                auth++;
                request.Headers.Add("X-Moonshot-Key", "fixture");
                return ValueTask.CompletedTask;
            });
            var reply = new StringBuilder();
            await foreach (var part in api.StreamChatAsync(ChatProtocol.ApiChat, model, chat, token, onRetryWait: waits.Add)) reply.Append(part);
            Require(reply.ToString() == "Reply" && auth == 1 && requests.Count == 2 && requests[0].Checkpoint == "1" &&
                requests[1] == (requests[0].Body, "opaque", "fixture") && waits.SequenceEqual(new HttpStatusCode?[] { HttpStatusCode.TooManyRequests, null }),
                "Gateway chat did not replay the same serialized request with the protected checkpoint and millisecond hint.");
        }

        await RejectedAsync(() => Limited(HttpStatusCode.ServiceUnavailable, "0"), expectedCalls: 4);
        await RejectedAsync(() => Limited(HttpStatusCode.ServiceUnavailable, "66"), expectedCalls: 1);
        await RejectedAsync(() => Limited(HttpStatusCode.TooManyRequests, "0", retryToken: null), expectedCalls: 1);
        await RejectedAsync(() => Limited(HttpStatusCode.TooManyRequests, "0", shouldRetry: false), expectedCalls: 1);

        var canceledCalls = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var waitingClient = new HttpClient(new FakeHandler((_, _) =>
        {
            canceledCalls++;
            return Task.FromResult(Limited(HttpStatusCode.TooManyRequests, "30"));
        }));
        var waitingApi = Api(waitingClient);
        try
        {
            await foreach (var _ in waitingApi.StreamChatAsync(ChatProtocol.ApiChat, model, chat, stop.Token,
                onRetryWait: status => { if (status.HasValue) stop.Cancel(); })) { }
            throw new InvalidOperationException("Stop did not cancel the retry wait.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(canceledCalls == 1, "Canceling backoff sent another request.");

        async Task RejectedAsync(Func<HttpResponseMessage> response, int expectedCalls)
        {
            var calls = 0;
            using var http = new HttpClient(new FakeHandler((_, _) => { calls++; return Task.FromResult(response()); }));
            try
            {
                await foreach (var _ in Api(http).StreamChatAsync(ChatProtocol.ApiChat, model, chat, token)) { }
                throw new InvalidOperationException("The rejected chat unexpectedly succeeded.");
            }
            catch (ClientFailure) { }
            Require(calls == expectedCalls, $"Expected {expectedCalls} attempts, got {calls}.");
        }

        static StreaikApi Api(HttpClient http) => new(http, new Uri("https://gateway.invalid/"), (_, _, _) => ValueTask.CompletedTask);
        static HttpResponseMessage Limited(HttpStatusCode status, string seconds, string? milliseconds = null, string? retryToken = "1", bool shouldRetry = true)
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Add("x-should-retry", shouldRetry ? "true" : "false");
            response.Headers.Add("Retry-After", seconds);
            if (milliseconds is not null) response.Headers.Add("retry-after-ms", milliseconds);
            if (retryToken is not null) response.Headers.Add(checkpoint, retryToken);
            return response;
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
