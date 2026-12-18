using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static partial class ChatMcpChecks
{
    private static async Task CheckClientTimeoutAsync(CancellationToken token)
    {
        foreach (var scenario in new[] { "valid", "legacy", "no reset", "wrong token", "repeated", "hard limit", "form limit", "cancel" })
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var clock = new McpClock();
            var server = new McpServer(Guid.NewGuid(), "Progress", new(Endpoint, []), null, [], []);
            using var http = new HttpClient(new Handler(async (request, ct) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var json = body.RootElement;
                var method = json.GetProperty("method").GetString();
                if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
                var id = json.GetProperty("id").GetInt32();
                if (method == "server/discover") return scenario == "legacy" ? new(HttpStatusCode.BadRequest) : Json(Reply(
                    """{"capabilities":{"tools":{}},"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"progress"}}}"""));
                if (method == "initialize") return Json(Reply(
                    """{"capabilities":{"tools":{}},"protocolVersion":"2025-11-25","serverInfo":{"name":"progress"}}"""));

                var meta = PortableConversations.Value(json.GetProperty("params"), "_meta");
                var progress = PortableConversations.Value(meta, "progressToken");
                Check(method == "tools/call" && (scenario == "no reset" ? progress.ValueKind == JsonValueKind.Undefined : progress.GetInt32() == id),
                    "only tool calls with reset enabled request progress");
                if (scenario != "legacy")
                    Check(meta.TryGetProperty("io.modelcontextprotocol/protocolVersion", out _), "progress preserves the stateless MCP metadata");
                if (scenario == "form limit")
                    return Json(Reply("""
                        {"resultType":"input_required","inputRequests":{"approval":{"method":"elicitation/create",
                          "params":{"mode":"form","message":"Continue?","requestedSchema":{"type":"object","properties":{}}}}}}
                        """));

                var notification = $$$"""{"jsonrpc":"2.0","method":"notifications/progress","params":{"progressToken":{{{(scenario == "wrong token" ? id + 1 : id)}}},"progress":1}}""";
                var done = Reply("""{"content":[]}""");
                (int Seconds, string Message)[] events = scenario switch
                {
                    "hard limit" => [(50, notification), (50, notification.Replace("\"progress\":1", "\"progress\":2")), (21, done)],
                    "repeated" => [(50, notification), (50, notification), (11, done)],
                    _ => [(50, notification), (20, done)]
                };
                var content = new StreamContent(new McpEventStream(clock, events, scenario == "cancel" ? caller : null));
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return new(HttpStatusCode.OK) { Content = content };

                string Reply(string result) => $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""";
            }));
            var input = JsonSerializer.SerializeToElement(new { });
            var discovery = new McpChatDiscovery([new("observe", null, null, input, default)], [], [], false, true);
            var selected = new ChatMcpServer(server, discovery, new McpChatConnection(http, server) { Clock = clock }, _ => throw new InvalidOperationException())
            { FromPlugin = scenario == "valid" };
            var target = scenario == "valid" ? ChatTarget.Gateway : ChatTarget.Direct;
            var settings = new ChatMcpSettings { ToolTimeoutMinutes = 1, ResetTimeoutOnProgress = scenario != "no reset" };
            var turn = new ChatMcpTurn(target, ChatProtocol.ApiChat, settings, [selected], elicit: (_, ct) =>
            {
                Check(scenario == "form limit", "only the form scenario should elicit input");
                clock.Advance(121);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("MCP call outlived its deadline while awaiting form input.");
            });
            try
            {
                _ = await turn.Tools.Single().Run(input, null!, caller.Token);
                Check(scenario is "valid" or "legacy", $"unexpected completion for progress scenario '{scenario}'");
            }
            catch (ClientFailure error) when (scenario is "no reset" or "wrong token" or "repeated" or "hard limit" or "form limit")
            { Check(error.Message == "The MCP request timed out.", $"expected deadline for progress scenario '{scenario}'"); }
            catch (OperationCanceledException) when (scenario == "cancel" && caller.IsCancellationRequested) { }
        }
    }

    private sealed class McpEventStream(McpClock clock, (int Seconds, string Message)[] events, CancellationTokenSource? caller) : MemoryStream
    {
        private int _event;
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_event == events.Length) return ValueTask.FromResult(0);
            if (_event == 1) caller?.Cancel();
            var (seconds, message) = events[_event++];
            clock.Advance(seconds);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Encoding.UTF8.GetBytes($"data: {message}\n\n", buffer.Span));
        }
    }

    private sealed class McpClock : TimeProvider
    {
        private TimeSpan _now;
        private readonly List<Timer> _timers = [];

        internal void Advance(int seconds)
        {
            _now += TimeSpan.FromSeconds(seconds);
            foreach (var timer in _timers.ToArray()) timer.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class Timer(McpClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan? _due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Check(period == Timeout.InfiniteTimeSpan, "MCP timeouts are one-shot");
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }
            public void Fire()
            {
                if (_due is not { } due || due > clock._now) return;
                _due = null;
                callback(state);
            }
            public void Dispose() => clock._timers.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
