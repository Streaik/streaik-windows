using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class SciSpaceChecks
{
    internal static void Run()
    {
        const string model = "scispace/agent";
        var catalog = new CatalogItem(model, "SciSpace", null, ["scispace"], "language");
        var reply = new ReplyAccumulator(catalog, ChatTarget.Gateway, DateTimeOffset.UtcNow);
        var observer = new SciSpaceChat();
        Observe("""{"type":"response.output_item.done","item":{"type":"mcp_call","id":"scispace-task-active","server_label":"scispace","name":"scispace_task","output":{"active":true,"receipt":"live","session_id":"task_fixture"}}}""");
        Check(SciSpaceChat.ActiveReference(reply) == "live", "active Stop reference");
        Observe("""{"type":"response.output_item.done","item":{"type":"mcp_call","id":"scispace-task-final","server_label":"scispace","name":"scispace_task","output":{"active":false,"receipt":"done","session_id":"task_fixture"}}}""");
        Check(SciSpaceChat.ActiveReference(reply) is null, "terminal reference is not stoppable");
        Observe("""
        {"type":"response.completed","response":{"metadata":{"gateway":{"cost":0.125}},"providerMetadata":{"scispace":{"status":"completed","run":{
          "id":"run_fixture","usage":{"input_tokens":8,"output_tokens":4,"total_tokens":12,"cost":0.125},
          "output":{"citations":[{"type":"file","path":"/report.csv","page":7,"label":"[1]"}]}}}}}}
        """);
        var saved = JsonSerializer.SerializeToElement(reply.Snapshot(completed: true), PortableConversations.Json);
        var previous = saved.Deserialize<UIMessage>(PortableConversations.Json)!;
        Check(previous.Parts.Any(part => part.Type == "source-document"), "file citation retained");
        Check(saved.ToString().Contains("0.125", StringComparison.Ordinal), "measured cost retained");
        var chat = new Conversation { Target = ChatTarget.Gateway, Messages = [
            PortableConversations.TextMessage(Role.user, "old prompt"), previous,
            PortableConversations.Message(Role.user, [new TextUIPart { Text = "follow up" },
                new FileUIPart { Filename = "current.csv", MediaType = "text/csv", Url = "data:text/csv;base64,YSxi" }]) ] };
        foreach (var protocol in new[] { ChatProtocol.ApiChat, ChatProtocol.Responses, ChatProtocol.Messages, ChatProtocol.ChatCompletions })
        {
            var request = ChatWire.Request(protocol, model, chat, null, null, ChatToolChoice.Automatic);
            var json = JsonSerializer.Serialize(request, request.GetType(), PortableConversations.Json);
            Check(json.Contains("current.csv", StringComparison.Ordinal) && json.Contains("scispace-task-final", StringComparison.Ordinal)
                && !json.Contains("old prompt", StringComparison.Ordinal) && !json.Contains("scispace-task-active", StringComparison.Ordinal), $"saved replay on {protocol}");
        }

        void Observe(string raw)
        {
            using var json = JsonDocument.Parse(raw);
            observer.Observe(reply, ChatProtocol.Responses, json.RootElement);
        }
        static void Check(bool success, string name)
        {
            if (!success) throw new InvalidOperationException($"SciSpace: {name}.");
        }
    }
}
