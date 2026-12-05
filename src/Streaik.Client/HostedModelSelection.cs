using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

public sealed record HostedModelSelection(DecisionRequest Request, IReadOnlyList<CatalogItem> Candidates)
{
    private const string Tool = "select_model";

    public static bool Supports(ChatProtocol protocol, IReadOnlyList<CatalogItem> models) =>
        protocol is ChatProtocol.ApiChat or ChatProtocol.Responses && models.Count > 1
        && models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() == models.Count
        && models.All(model => ChatDecisions.QualifiedProvider(model.Id) is not null && !ChatDecisions.IsManagedAgent(model.Id)
            && model.Id != ChatDecisions.InteractiveModel);

    internal JsonObject AddTo(object payload, ChatProtocol protocol)
    {
        var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), Json)!.AsObject();
        body["model"] = Request.Model;
        if (body["tools"] is not JsonArray tools) body["tools"] = tools = new();
        var options = new JsonObject { ["models"] = new JsonArray(Candidates.Select(item => (JsonNode?)JsonValue.Create(item.Id)).ToArray()) };
        tools.Add(protocol == ChatProtocol.ApiChat
            ? new JsonObject { ["name"] = Tool, ["inputSchema"] = new JsonObject { ["type"] = "object", [Tool] = options } }
            : new JsonObject { ["type"] = Tool, ["name"] = Tool, ["models"] = options["models"]!.DeepClone() });
        return body;
    }

    internal CatalogItem? ReportedWinner(ChatProtocol protocol, JsonElement chunk)
    {
        var type = String(chunk, "type");
        var id = protocol == ChatProtocol.ApiChat && type is "start" or "finish" or "message-metadata"
            ? String(Value(chunk, "messageMetadata"), "model")
            : protocol == ChatProtocol.Responses && type is "response.created" or "response.in_progress" or "response.completed"
                ? String(Value(chunk, "response"), "model") : null;
        return id is null ? null : Candidates.FirstOrDefault(candidate => candidate.Id == id);
    }
}
