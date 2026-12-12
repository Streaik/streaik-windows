using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class WindowsLocalToolChecks
{
    private const string Capture = "local_windows_capture";
    private static readonly CatalogItem Model = new("openai/gpt-4.1-mini", "GPT-4.1 mini", null, ["openai"], "language");
    private static readonly string[] Ids = ["windows-search", "windows-clipboard", "windows-window-inspector", "windows-ocr",
        "windows-system-information", "windows-app-launcher", "windows-powershell"];

    internal static async Task RunAsync()
    {
        var tools = LocalPlugins.Enabled(Ids);
        Check(WindowsLocalPlugins.All.Select(plugin => plugin.Id).SequenceEqual(Ids) && tools.Count == 23
            && tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() == 23, "Expected 23 unique tools in exactly seven Windows plugins.");
        Check(LocalPlugins.Enabled(new Preferences().LocalPlugins).All(tool => !tool.RequiresGatewayApproval)
            && LocalPlugins.Enabled(["windows-notifications", "local-files"]).Count == 0, "Windows tools are opt-in and exclude Notifications and Files.");
        Check(tools.All(tool => tool.RequiresGatewayApproval && !tool.RequiresReview && tool.ReplayCurrentTurnOnly
            && !tool.Schema.GetProperty("additionalProperties").GetBoolean()), "Windows tools must use gateway approvals and closed input schemas.");
        var capture = tools.Single(tool => tool.Name == Capture);
        var props = capture.Schema.GetProperty("properties");
        Check(props.GetProperty("source").GetProperty("enum").EnumerateArray().Select(value => value.GetString()).SequenceEqual(["window", "screen", "picker"])
            && props.GetProperty("source").GetProperty("default").GetString() == "picker"
            && props.GetProperty("windowHandle").GetProperty("pattern").GetString() == "^0x[0-9A-Fa-f]{1,16}$", "Capture selectors and opaque HWND contract changed.");
        foreach (var target in Enum.GetValues<ChatTarget>()) foreach (var protocol in Enum.GetValues<ChatProtocol>())
            Check(LocalPlugins.ForRoute(tools, target, protocol).Count == (target == ChatTarget.Gateway && protocol == ChatProtocol.ApiChat ? 23 : 0),
                "Windows tools were advertised outside the existing gateway approval route.");
        await GatewayAsync("approve", capture);
        await GatewayAsync("decline", capture);
        await GatewayAsync("no-approval", capture);
        await GatewayAsync("no-handler", capture);
        await SharedBoundsAsync(tools);
    }

    private static async Task GatewayAsync(string scenario, LocalTool tool)
    {
        var chat = new Conversation { Target = ChatTarget.Gateway, Messages = [PortableConversations.TextMessage(Role.user, "Capture the test window.")] };
        var calls = 0;
        var reviews = 0;
        var input = JsonSerializer.SerializeToElement(new { source = "window", windowHandle = "0x123", processId = 42 });
        using var fixture = new Fixture((round, request) =>
        {
            if (round == 1)
            {
                var offered = request.GetProperty("tools").EnumerateArray().ToArray();
                if (scenario == "no-handler")
                {
                    Check(offered.Length == 0, "No native session handler: Windows tool should not be offered.");
                    return Sse(new { type = "finish", finishReason = "stop" });
                }
                Check(offered.Single().GetProperty("name").GetString() == Capture
                    && JsonElement.DeepEquals(offered[0].GetProperty("inputSchema").GetProperty("properties"), tool.Schema.GetProperty("properties")),
                    "API Chat altered the native tool's input contract.");
                var available = new { type = "tool-input-available", toolName = Capture, toolCallId = "capture", input, dynamic = true };
                var finish = new { type = "finish", finishReason = "tool-calls" };
                return scenario == "no-approval" ? Sse(available, finish) : Sse(available,
                    new { type = "tool-approval-request", toolCallId = "capture", approvalId = "gateway-approved", signature = "fixture-proof" }, finish);
            }
            var parts = request.GetProperty("messages").EnumerateArray().SelectMany(message => message.GetProperty("parts").EnumerateArray()).ToArray();
            if (round == 2)
            {
                var part = parts.Single(part => PortableConversations.String(part, "toolCallId") == "capture");
                Check(part.GetProperty("approval").GetProperty("id").GetString() == "gateway-approved"
                    && part.GetProperty("approval").GetProperty("signature").GetString() == "fixture-proof"
                    && part.GetProperty("approval").GetProperty("approved").GetBoolean() == (scenario == "approve"), "Gateway approval proof or decision changed.");
                if (scenario == "approve")
                {
                    var output = part.GetProperty("output");
                    Check(calls == 1 && !output.TryGetProperty("structuredContent", out _)
                        && output.GetProperty("content")[1].GetProperty("type").GetString() == "image"
                        && !output.GetRawText().Contains("private-window-title"), "Text filtering must remove duplicated metadata without withholding an enabled image.");
                }
                else Check(calls == 0 && !part.TryGetProperty("output", out _), "A declined tool was executed or returned a result.");
            }
            else Check(parts.All(part => PortableConversations.String(part, "toolCallId") != "capture"), "Sensitive Windows results must not replay on later turns.");
            return Sse(new { type = "finish", finishReason = "stop" });
        });
        using var http = new HttpClient(fixture);
        var api = new StreaikApi(http, new("https://gateway.invalid"), (_, _, _) => ValueTask.CompletedTask);
        var context = new LocalToolContext([Model], new LocalState(Path.GetTempPath()), "fixture", chat.Id, (_, _) => Task.FromResult(false))
        {
            RunWindowsTool = scenario == "no-handler" ? null : (name, args, _) =>
            {
                Check(reviews == 1 && name == Capture && JsonElement.DeepEquals(input, args), "Native call ran before review or changed the arguments.");
                calls++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    isError = false, structuredContent = new { title = "private-window-title" },
                    content = new object[] { new { type = "text", text = "private-window-title" }, new { type = "image", mimeType = "image/png", data = "AA==" } }
                }));
            }
        };
        async Task SendAsync()
        {
            await foreach (var _ in api.StreamChatAsync(ChatProtocol.ApiChat, Model, chat, default, tools: [tool], toolContext: context,
                toolOutput: new() { Text = false, Images = true }, approveTool: (_, _) => { reviews++; return Task.FromResult(scenario == "approve"); })) { }
        }
        if (scenario == "no-approval")
        {
            try { await SendAsync(); }
            catch (ClientFailure error) when (error.Message.Contains("valid approval"))
            {
                Check(calls == 0 && reviews == 0 && fixture.Calls == 1, "Unapproved call reached native execution.");
                return;
            }
            throw new InvalidOperationException("Missing gateway approval accepted.");
        }
        await SendAsync();
        if (scenario == "no-handler") { Check(calls == 0 && reviews == 0, "Missing host unexpectedly reviewed or ran a tool."); return; }
        chat.Messages.Add(PortableConversations.TextMessage(Role.user, "Follow-up turn."));
        await SendAsync();
        Check(calls == (scenario == "approve" ? 1 : 0) && reviews == 1 && fixture.Calls == 3, "Tool execution or approval repeated on continuation.");
    }

    private static async Task SharedBoundsAsync(IReadOnlyList<LocalTool> tools)
    {
        var script = tools.Single(tool => tool.Name == "local_powershell_execute");
        var context = new LocalToolContext([], new LocalState(Path.GetTempPath()), "fixture", "chat", (_, _) => Task.FromResult(false));
        var calls = 0;
        var routine = script with { Run = (_, _, _) => { calls++; return ValueTask.FromResult<object>(new { value = new string('x', 300_000) }); } };
        var input = JsonSerializer.SerializeToElement(new { script = new string('\u2028', 262144) });
        var (output, error) = await LocalPlugins.ExecuteAsync(routine, input, context, default);
        Check(error is null && output is not null && calls == 1, "A valid expanded script or larger local result exceeded the old shared limits.");
        (_, error) = await LocalPlugins.ExecuteAsync(routine, JsonSerializer.SerializeToElement(new { script = new string('x', LocalPlugins.ArgumentLimit) }), context, default);
        Check(error is not null && calls == 1, "Over-limit argument reached execution.");

        var synthetic = JsonSerializer.SerializeToElement(new { content = new[] { new { type = "image", mimeType = "image/png",
            data = new string('A', ((20 * 1024 * 1024 + 2) / 3) * 4) } } });
        var capture = tools.Single(tool => tool.Name == Capture) with { Run = (_, _, _) => ValueTask.FromResult<object>(synthetic) };
        (output, error) = await LocalPlugins.ExecuteAsync(capture, JsonSerializer.SerializeToElement(new { }), context, default);
        Check(error is null && output.HasValue, "The base64 size of a 20 MiB PNG must fit the shared result limit.");
    }

    private static HttpResponseMessage Sse(params object[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(events.Select(value => $"data: {JsonSerializer.Serialize(value)}\n\n")) + "data: [DONE]\n\n",
            Encoding.UTF8, "text/event-stream")
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture(Func<int, JsonElement, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return respond(++Calls, body.RootElement);
        }
    }
}
