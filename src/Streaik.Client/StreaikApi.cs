using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public enum ChatProtocol { ApiChat, Responses, Messages, ChatCompletions }
public enum ChatTarget { Gateway, Agents }
public enum ChatToolChoice { Automatic, None }
public enum ApiOperation { Catalog, Chat, Image, Skill, Decision }

public static class ChatRoutes
{
    public static bool SupportsToolChoice(ChatTarget target) => target == ChatTarget.Gateway;

    public static string Path(this ChatProtocol route) => route switch
    {
        ChatProtocol.ApiChat => "api/chat",
        ChatProtocol.Responses => "v1/responses",
        ChatProtocol.Messages => "v1/messages",
        ChatProtocol.ChatCompletions => "v1/chat/completions",
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };
}

public sealed record CatalogItem(string Id, string Name, string? Description, string[] Providers, string? Type)
{
    public string[] Tags { get; init; } = [];
    public int? ContextWindow { get; init; }
    public int? MaxTokens { get; init; }
    public JsonElement? Pricing { get; init; }
}
public sealed record ApiAccess(ApiOperation Operation, CatalogItem? Item = null, string? Provider = null, IReadOnlyList<string>? CandidateProviders = null);
public sealed class ClientFailure(string message) : Exception(message);
public sealed record CentralSkill(string Id, string Name, string Description, string? DefaultVersion, string? LatestVersion);
public sealed record CentralSkillPage(IReadOnlyList<CentralSkill> Skills, string? NextCursor);

public sealed class StreaikApi(HttpClient http, Uri root,
    Func<HttpRequestMessage, ApiAccess, CancellationToken, ValueTask> authenticate)
{
    public async Task<IReadOnlyList<CatalogItem>> CatalogAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, "v1/models"));
        using var response = await SendAsync(request, new(ApiOperation.Catalog), deadline.Token);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
        if (Property(json.RootElement, "data") is not { ValueKind: JsonValueKind.Array } data)
            throw new ClientFailure("The service returned an invalid catalog.");

        return data.EnumerateArray().Select(entry =>
        {
            var id = Text(entry, "id");
            return new CatalogItem(id, Text(entry, "name") is { Length: > 0 } name ? name : id,
                Text(entry, "description"), Strings(entry, "providers"), Text(entry, "type"))
            {
                Tags = Strings(entry, "tags"), ContextWindow = TokenLimit(entry, "context_window"), MaxTokens = TokenLimit(entry, "max_tokens"),
                Pricing = Property(entry, "pricing") is { ValueKind: JsonValueKind.Object } pricing ? pricing.Clone() : null
            };
        }).Where(m => !string.IsNullOrWhiteSpace(m.Id)).DistinctBy(m => (m.Id, IsDecision: m.Type == "decision")).ToArray();
    }

    public async Task<DecisionResult> DecideAsync(DecisionRequest decision, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (decision.Endpoint is not (DecisionEndpoint.V1 or DecisionEndpoint.Api) || ChatDecisions.QualifiedProvider(decision.Model) is not { } provider
            || decision.Choices.Length < 2 || decision.Choices.Select(choice => choice.Value).Distinct(StringComparer.Ordinal).Count() != decision.Choices.Length)
            throw new ClientFailure("Invalid Decisions request.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var payload = ChatDecisions.Body(decision);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, decision.Endpoint.Path()[1..]))
        { Content = JsonContent.Create(payload, payload.GetType(), options: ChatWire.Json) };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendAsync(request, new(ApiOperation.Decision, Provider: provider), deadline.Token);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
        cancellationToken.ThrowIfCancellationRequested();
        return ChatDecisions.Read(decision, json.RootElement) ?? throw new ClientFailure("Decisions did not return one of the offered choices.");
    }

    public async Task<JsonElement> AgentDetailsAsync(string id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") throw new ClientFailure("Invalid agent ID.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, "v1/models/" + Uri.EscapeDataString(id)));
        using var response = await SendAsync(request, new(ApiOperation.Catalog), deadline.Token);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
        if (json.RootElement.ValueKind != JsonValueKind.Object || Text(json.RootElement, "id") != id)
            throw new ClientFailure("The service returned invalid agent details.");
        return json.RootElement.Clone();
    }

    public async Task<CentralSkillPage> ListSkillsAsync(string? after, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var path = "v1/skills?limit=50" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, path));
        // A skill listing uses the same credentials as model discovery (configured keys or the account token).
        using var response = await SendAsync(request, new(ApiOperation.Catalog), deadline.Token);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
        var page = json.RootElement;
        var more = Property(page, "has_more").ValueKind;
        if (Property(page, "data") is not { ValueKind: JsonValueKind.Array } data || more is not (JsonValueKind.True or JsonValueKind.False))
            throw new ClientFailure("The gateway returned an invalid skills catalog.");
        string? next = more == JsonValueKind.True ? Text(page, "last_id") : null;
        if (next is not null && (string.IsNullOrWhiteSpace(next) || next == after || data.GetArrayLength() == 0))
            throw new ClientFailure("The gateway returned an invalid skills cursor.");

        string? Version(JsonElement skill, string field) => Text(skill, field) is { Length: > 0 } value ? value : null;
        var skills = data.EnumerateArray().Select(item =>
        {
            var id = Text(item, "id");
            var name = Text(item, "name");
            return new CentralSkill(id, string.IsNullOrWhiteSpace(name) ? id : name,
                Text(item, "description"), Version(item, "default_version"), Version(item, "latest_version"));
        }).Where(item => !string.IsNullOrWhiteSpace(item.Id)).DistinctBy(item => item.Id).ToArray();
        return new(skills, next);
    }

    public async Task<JsonObject> PrepareShellSkillAsync(CentralSkill entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OpenAIShellSkills.TryCentralId(entry.Id, out var provider, out var skill)) throw new ClientFailure("Invalid skill ID.");
        if (provider == "openai") return OpenAIShellSkills.Reference(skill);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, $"v1/skills/{provider}/{Uri.EscapeDataString(skill)}/content"));
        request.Headers.Accept.ParseAdd("application/zip");
        using var response = await SendAsync(request, new(ApiOperation.Skill, Provider: provider), token);
        if (response.Content.Headers.ContentType?.MediaType != "application/zip" || response.Content.Headers.ContentLength > LocalSkills.BundleLimit)
            throw new ClientFailure("The gateway did not return a supported skill ZIP.");
        using var archive = new MemoryStream();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (archive.Length + count > LocalSkills.BundleLimit) throw new ClientFailure("The skill ZIP exceeds 16 MiB.");
            archive.Write(buffer, 0, count);
        }
        archive.Position = 0;
        return await OpenAIShellSkills.InlineCentralAsync(archive, token);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(ChatProtocol protocol, CatalogItem model,
        Conversation conversation, [EnumeratorCancellation] CancellationToken cancellationToken, RequestContext? context = null,
        ReplyAccumulator? reply = null, string? instructions = null, ChatToolChoice toolChoice = ChatToolChoice.Automatic,
        IReadOnlyList<LocalTool>? tools = null, LocalToolContext? toolContext = null,
        ToolOutputPreferences? toolOutput = null, Action? onProgress = null, AppAgentDefinition? inlineAgent = null,
        IReadOnlyDictionary<string, JsonObject>? providerSettings = null, HostedModelSelection? hostedSelection = null,
        Action<CatalogItem>? onModelSelected = null, Action<bool>? onLocalToolActivity = null)
    {
        if (inlineAgent is not null && conversation.Target != ChatTarget.Agents)
            throw new ArgumentException("Inline agents require the Agents route.", nameof(inlineAgent));
        if (hostedSelection is not null && (conversation.Target != ChatTarget.Gateway || !HostedModelSelection.Supports(protocol, hostedSelection.Candidates)
            || ChatDecisions.QualifiedProvider(hostedSelection.Request.Model) is null))
            throw new ClientFailure("Hosted model selection is unavailable on this route.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        // Capture options before any request or tool runs. Hosted can change the answer provider once.
        var provider = ChatProviderSettings.Prepare(conversation.Target, protocol, model.Id, providerSettings);
        var candidateOptions = hostedSelection?.Candidates.ToDictionary(candidate => candidate.Id,
            candidate => ChatProviderSettings.Prepare(conversation.Target, protocol, candidate.Id, providerSettings), StringComparer.Ordinal);
        var enabled = toolChoice == ChatToolChoice.None || toolContext is null ? [] : (tools ?? []).ToArray();
        if (enabled.Length > 0)
            reply ??= new ReplyAccumulator(model, conversation.Target, DateTimeOffset.UtcNow);
        var definitions = enabled.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var previous = enabled.Length == 0 ? [] : LocalToolWire.Invocations(conversation.Messages.SelectMany(message => message.Parts))
            .Select(part => part.ToolCallId).ToHashSet(StringComparer.Ordinal);
        var executed = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; ; round++)
        {
            var native = enabled.Length != 0 && protocol != ChatProtocol.ApiChat ? new NativeToolCalls(protocol) : null;
            var hosted = round == 0 ? hostedSelection : null;
            CatalogItem? winner = null;
            var requestOptions = provider;
            if (hosted is not null && protocol == ChatProtocol.ApiChat && requestOptions is null)
                requestOptions = candidateOptions!.Values.FirstOrDefault(options => options is not null);
            if (hosted is not null && protocol == ChatProtocol.Responses && hosted.Candidates.Any(candidate =>
                ChatProviderSettings.ProviderId(candidate.Id) != ChatProviderSettings.ProviderId(model.Id))) requestOptions = null;
            await foreach (var delta in StreamRoundAsync(protocol, model, conversation, token, context, reply, instructions, toolChoice, enabled, native, toolOutput, onProgress,
                inlineAgent, requestOptions, hosted, ReportWinner))
                yield return delta;

            if (hosted is not null && winner is null)
                throw new ClientFailure("The gateway did not report one of the offered models.");

            if (enabled.Length == 0 || reply is null) yield break;
            if (native is not null)
                foreach (var part in native.Completed()) reply.Apply(part);
            var calls = LocalToolWire.Invocations(reply.Snapshot(true).Parts)
                .Where(part => part.ProviderExecuted != true && part.State is "input-available" or "approval-requested").ToArray();
            if (calls.Length == 0) yield break;
            onProgress?.Invoke();
            if (round >= 8 || calls.Length > NativeToolCalls.MaxCalls || executed.Count + calls.Length > 32)
                throw new ClientFailure("The reply reached its local tool limit.");
            // Validate the entire batch first, before any side effects. Only fresh, declared calls from this stream can execute.
            foreach (var call in calls)
            {
                if (call.ToolCallId is not { Length: > 0 and <= 256 } id || !executed.Add(id)
                    || previous.Contains(id)
                    || !definitions.ContainsKey(LocalToolWire.Name(call)) || call.Input is not JsonElement { ValueKind: JsonValueKind.Object }
                    || protocol == ChatProtocol.ApiChat && (call.State != "approval-requested" || call.Approval?.Id is not { Length: > 0 }))
                    throw new ClientFailure("The service did not return a valid request for an enabled local tool.");
            }
            onLocalToolActivity?.Invoke(true);
            try
            {
                foreach (var call in calls)
                {
                    var (output, error) = await LocalPlugins.ExecuteAsync(definitions[LocalToolWire.Name(call)], (JsonElement)call.Input!, toolContext!, token);
                    reply.SetLocalToolResult(call.ToolCallId, output, error, protocol);
                    onProgress?.Invoke();
                }
            }
            finally { onLocalToolActivity?.Invoke(false); }
            conversation.Messages.Add(reply.Snapshot(true));
            reply.Reset();
            onProgress?.Invoke();

            void ReportWinner(CatalogItem selected)
            {
                if (winner?.Id == selected.Id) return;
                if (winner is not null) throw new ClientFailure("The gateway reported conflicting model decisions.");
                winner = model = selected;
                provider = candidateOptions!.GetValueOrDefault(selected.Id);
                reply?.SetAnswerModel(selected);
                onModelSelected?.Invoke(selected);
            }
        }
    }

    private async IAsyncEnumerable<string> StreamRoundAsync(ChatProtocol protocol, CatalogItem model, Conversation conversation,
        [EnumeratorCancellation] CancellationToken token, RequestContext? context, ReplyAccumulator? reply, string? instructions,
        ChatToolChoice toolChoice, IReadOnlyList<LocalTool> tools, NativeToolCalls? native, ToolOutputPreferences? toolOutput, Action? onProgress,
        AppAgentDefinition? inlineAgent, ChatProviderRequest? provider, HostedModelSelection? hosted,
        Action<CatalogItem> onModelSelected)
    {
        var payload = ChatWire.Request(protocol, model.Id, conversation, context, instructions, toolChoice, tools, toolOutput, replayTools: hosted is null);
        if (provider is not null) payload = ChatWire.WithProviderSettings(payload, protocol, provider);
        if (hosted is not null) payload = hosted.AddTo(payload, protocol);
        if (inlineAgent is not null)
        {
            var body = JsonSerializer.SerializeToNode(payload, payload.GetType(), PortableConversations.Json)!.AsObject();
            body.Remove("model");
            body["agent"] = JsonNode.Parse(inlineAgent.ToJson().GetRawText());
            payload = body;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, protocol.Path()))
        {
            Content = JsonContent.Create(payload, payload.GetType(), options: PortableConversations.Json)
        };
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (provider?.Headers is { } headers)
            foreach (var (name, value) in headers) request.Headers.Add(name, value);
        var access = hosted is null ? new ApiAccess(ApiOperation.Chat, model)
            : new(ApiOperation.Decision, Provider: ChatDecisions.QualifiedProvider(hosted.Request.Model), CandidateProviders: hosted.Candidates
                .Select(candidate => ChatDecisions.QualifiedProvider(candidate.Id)!).Distinct(StringComparer.Ordinal).ToArray());
        using var response = await SendAsync(request, access, token);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new ClientFailure("The service did not return a chat stream.");

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var frame = new StringBuilder();
        var terminal = false;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (frame.Length != 0) frame.Append('\n');
                var data = line.AsSpan(5);
                frame.Append(data.StartsWith(" ") ? data[1..] : data);
                if (frame.Length > 16 * 1024 * 1024) throw new ClientFailure("A chat event exceeded the supported size.");
            }
            else if (line.Length == 0 && frame.Length != 0)
            {
                var data = frame.ToString();
                frame.Clear();
                if (data == "[DONE]")
                {
                    terminal |= protocol == ChatProtocol.ChatCompletions;
                    break;
                }
                using var json = JsonDocument.Parse(data);
                var item = json.RootElement;
                var type = Text(item, "type");
                if (type is "error" or "abort" or "response.failed" or "response.incomplete" || Property(item, "error").ValueKind == JsonValueKind.Object)
                    throw new ClientFailure("The service could not finish the reply. Check the model, credentials, or selected route.");
                if (hosted?.ReportedWinner(protocol, item) is { } winner) onModelSelected(winner);
                native?.Apply(item);
                var (delta, finished) = ChatWire.Receive(protocol, item, reply);
                terminal |= finished;
                onProgress?.Invoke();
                if (!string.IsNullOrEmpty(delta)) yield return delta;
            }
        }
        if (!terminal) throw new ClientFailure("The chat stream ended before the service finished its reply.");
    }

    public async Task<ImageBatch> GenerateImagesAsync(ImageRoute route, CatalogItem model, ImageDraft draft,
        ImageSettings settings, int count, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, route.Path()))
        {
            Content = ImageWire.Request(route, model.Id, draft, settings, count, out var options)
        };
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await SendAsync(request, new(ApiOperation.Image, model), deadline.Token);
            await response.Content.LoadIntoBufferAsync(ImageWire.MaxResponseBytes, deadline.Token);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
            // The response must be inline: never follow provider-returned URLs with credentials.
            return ImageWire.Read(route, json.RootElement, model.Id, options);
        }
        catch (JsonException) { throw new ClientFailure("The service returned an invalid image response."); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ClientFailure("Image generation timed out. Try again or request fewer images."); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, ApiAccess access, CancellationToken token)
    {
        await authenticate(request, access, token);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new ClientFailure(status switch
        {
            401 or 403 => "The service refused access. Check the selected provider key or Microsoft account.",
            404 or 405 or 501 => "The selected model or route is unavailable on this service.",
            400 or 422 when access.Operation == ApiOperation.Image => $"The service rejected the image request (HTTP {status}). Check the selected route, model, and image settings.",
            413 when access.Operation == ApiOperation.Image => "The service rejected the attachment size. Try smaller reference images.",
            429 => "The service is rate-limited. Wait and try again.",
            _ => $"The service returned HTTP {status}."
        });
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string Text(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.String } property
        ? property.GetString()! : "";
    private static string[] Strings(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray() : [];
    private static int? TokenLimit(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var count) && count > 0 ? count : null;
}
