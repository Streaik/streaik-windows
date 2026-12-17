using System.Text.Json;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class ComposerChecks
{
    public static void Run()
    {
        var first = Reply("""{"model":"openai/older","usage":{"promptTokens":25,"completionTokens":10},"cost":0.125}""");
        using var priced = JsonDocument.Parse("""
            {"type":"dynamic-tool","toolName":"fixture","toolCallId":"signed","state":"output-available",
             "approval":{"id":"review","approved":true,"signature":"fixture-signature"},
             "output":{"content":[],"_meta":{"gateway":{"cost":0.0625},"private":"client only"}}}
            """);
        var pricedTool = PortableConversations.Part(priced.RootElement);
        var pendingTool = Tool("input-available", "1");
        var errorTool = Tool("output-error", "1");
        var latest = Reply("""{"model":"openai/winner","usage":{"totalTokens":"2034"},"providerMetadata":{"gateway":{"cost":0}}}""",
            pricedTool, pendingTool, errorTool, Tool("output-available", "-1"), Tool("output-available", "NaN"));
        var usage = ComposerUsage.From([first]);
        Check(usage is { Cost: null, ModelId: "openai/older", TokensUsed: 35 }, "One price isn't a conversation total; use input and output when needed.");
        Check(ComposerUsage.From([latest]) is { Cost: 0.0625, TokensUsed: 2034 }, "Zero is a valid reply price; count only completed tool results with valid costs.");
        Check(ComposerUsage.From([Reply("{}", pricedTool)]) is { Cost: null }, "A single tool price is not a conversation total.");
        Check(ComposerUsage.From([Reply("{}", pricedTool, Tool("output-available", "0"))]).Cost == 0.0625,
            "Two priced tool results alone are sufficient for a total.");
        var user = new UIMessage { Id = "user", Role = Role.user, Metadata = Fields("""{"totalTokens":1,"cost":100}"""), Parts = [pricedTool] };
        var unmetered = Reply("""{"model":"openai/last-but-unmetered"}""");
        var reopened = PortableConversations.Parse(PortableConversations.Write(new Conversation { Messages = [first, latest, user, unmetered] }));
        Check(ComposerUsage.From(reopened.Messages) is { Cost: 0.1875, TokensUsed: 2034, ModelId: "openai/winner" },
            "Reopened transcripts use the actual latest model with token metadata and don't count user costs.");
        var saved = reopened.Messages[1];
        var pages = ChatTranscript.Group(saved, true, false).OfType<ReplyActivity>().Single().Pages;
        Check(pages[0] is { Cost: 0.0625, ApprovalSignature: "fixture-signature" } &&
              pages.Skip(1).All(page => page is { Cost: null, ApprovalSignature: null }), "Only the completed signed tool has both badges after reopening.");
        Check(pages[0].Output.GetProperty("_meta").GetProperty("private").ValueEquals("client only"), "The transcript keeps the full result metadata.");
        var outbound = PortableConversations.Element(LocalToolWire.FilterPart(saved.Parts[0], null));
        Check(!outbound.GetProperty("output").TryGetProperty("_meta", out _) &&
              outbound.GetProperty("approval").GetProperty("signature").ValueEquals("fixture-signature"),
              "API Chat replay keeps the signature but omits result metadata even without filtering preferences.");
        var huge = Reply("""{"cost":"1.7976931348623157E+308"}""");
        Check(ComposerUsage.From([huge, huge]).Cost is null, "The total must stay finite.");
    }

    private static UIMessage Reply(string metadata, params UIMessagePart[] parts) => new()
    { Id = Guid.NewGuid().ToString(), Role = Role.assistant, Metadata = Fields(metadata), Parts = [.. parts] };

    private static Dictionary<string, object> Fields(string json) => JsonSerializer.Deserialize<Dictionary<string, object>>(json)!;

    private static ToolInvocationPart Tool(string state, string cost) => new()
    {
        Type = "dynamic-tool", ToolName = "fixture", ToolCallId = Guid.NewGuid().ToString(), State = state,
        Output = JsonSerializer.SerializeToElement(new { _meta = new { gateway = new { cost } } })
    };

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
