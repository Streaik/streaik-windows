using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.ChatCompletions.Models;

namespace Streaik.Client;

/// <summary>Native provider transport; it never sends Streaik service credentials or uses a Gateway route.</summary>
public sealed class DirectChatClient : IDisposable
{
    private static readonly ChatProtocol[] Protocols = [ChatProtocol.Responses, ChatProtocol.Messages, ChatProtocol.ChatCompletions];
    private readonly HttpClient _http;
    private readonly Func<string, string?> _getKey;
    private readonly Dictionary<string, Destination> _destinations;
    private readonly TimeProvider _clock;
    private sealed record Destination(ProviderProfile Profile, Uri Base, ChatProtocol[] Routes);

    public DirectChatClient(Func<string, string?> getKey)
        : this(getKey, ProviderDirectory.All, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { }

    internal DirectChatClient(Func<string, string?> getKey, IEnumerable<ProviderProfile> providers, HttpMessageHandler handler,
        TimeProvider? clock = null)
    {
        _getKey = getKey;
        _clock = clock ?? TimeProvider.System;
        _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _destinations = providers.Select(CreateDestination).OfType<Destination>()
            .ToDictionary(entry => entry.Profile.Id, StringComparer.OrdinalIgnoreCase);
    }

    private static Destination? CreateDestination(ProviderProfile profile)
    {
        if (!Uri.TryCreate(profile.ApiBaseUrl, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps
            || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0 || root.Host.Length == 0) return null;
        var endpoints = profile.Endpoints?.GetValueOrDefault("language") ?? profile.ChatEndpoints ?? [];
        var routes = Protocols.Where(protocol => endpoints.Contains("/" + protocol.Path(), StringComparer.Ordinal)).ToArray();
        return routes.Length == 0 ? null : new(profile, new Uri(root.AbsoluteUri.TrimEnd('/') + "/"), routes);
    }

    public bool Supports(CatalogItem model, ChatProtocol protocol) => Resolve(model, protocol) is not null;

    public ChatProtocol[] Routes(IEnumerable<CatalogItem> models, bool requireAll = false)
    {
        var candidates = models.ToArray();
        return candidates.Length == 0 ? [] : Protocols.Where(route => requireAll
            ? candidates.All(model => Supports(model, route)) : candidates.Any(model => Supports(model, route))).ToArray();
    }

    private Destination? Resolve(CatalogItem model, ChatProtocol protocol)
    {
        var provider = ChatProviderSettings.ProviderId(model.Id);
        return model.Type is null or "language" && provider is not null && _destinations.TryGetValue(provider, out var target)
            && target.Routes.Contains(protocol) && IsLanguage(target.Profile.Id, model.Id[(provider.Length + 1)..], model.Type)
            ? target : null;
    }

    public async Task<IReadOnlyList<CatalogItem>> CatalogAsync(IEnumerable<string> keyedProviders, CancellationToken cancellationToken)
    {
        var candidates = keyedProviders.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => _destinations.GetValueOrDefault(id)).OfType<Destination>();
        var results = await Task.WhenAll(candidates.Select(async target =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try { return (Models: await ListAsync(target, limit.Token), Error: (string?)null); }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (Models: new ModelCatalog([], []), Error: $"Could not load Direct models for {target.Profile.Name}.");
            }
        }));
        cancellationToken.ThrowIfCancellationRequested();
        var models = results.SelectMany(result => result.Models).DistinctBy(model => model.Id, StringComparer.Ordinal).ToArray();
        if (models.Length == 0 && results.FirstOrDefault(result => result.Error is not null).Error is { } error) throw new ClientFailure(error);
        return new ModelCatalog(models, results.SelectMany(result => result.Models.Rows).ToArray());
    }

    private async Task<ModelCatalog> ListAsync(Destination target, CancellationToken token)
    {
        var provider = target.Profile.Id;
        var models = new List<CatalogItem>();
        var rows = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        do
        {
            var path = "v1/models" + (after is null ? "" : "?after_id=" + Uri.EscapeDataString(after));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(target.Base, path));
            AddAuth(request, provider);
            using var response = await SendAsync(request, token);
            await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, token);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            if (Value(json.RootElement, "data") is not { ValueKind: JsonValueKind.Array } data)
                throw new ClientFailure("The provider returned an invalid model list.");
            foreach (var model in data.EnumerateArray())
            {
                var native = Text(model, "id");
                if (native is null) continue;
                rows.Add(model.Clone());
                var outputs = Value(Value(model, "architecture"), "output_modalities");
                var type = outputs.ValueKind == JsonValueKind.Array
                    ? outputs.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "text") ? "language" : "non-text"
                    : Text(model, "type");
                if (!IsLanguage(provider, native, type)) continue;
                var id = provider + "/" + native;
                models.Add(new(id, Text(model, "display_name") ?? Text(model, "name") ?? native, Text(model, "description"), [provider], "language")
                {
                    ContextWindow = TokenLimit(model, "context_window") ?? TokenLimit(model, "context_length"),
                    MaxTokens = TokenLimit(model, "max_tokens"), Pricing = target.Profile.TokenPricing?.GetValueOrDefault(id)
                });
            }
            after = null;
            if (provider == "anthropic" && Value(json.RootElement, "has_more").ValueKind == JsonValueKind.True)
            {
                after = Text(json.RootElement, "last_id");
                if (string.IsNullOrWhiteSpace(after) || after.Length > 512 || cursors.Count >= 100 || !cursors.Add(after))
                    throw new ClientFailure("The provider returned an invalid model-list cursor.");
            }
        } while (after is not null);
        return new ModelCatalog(models.ToArray(), rows.ToArray());
    }

    private static bool IsLanguage(string provider, string id, string? type)
    {
        if (id.Length is 0 or > 512 || id.Trim() != id || id.Any(char.IsControl)) return false;
        if (type is not (null or "model" or "language")) return false;
        if (provider == "openai" && id == "chat-latest") return type == "language";
        if (provider == "openai" && Regex.IsMatch(id, @"(?:^|[-_.])(audio|realtime|tts|transcribe|transcription|image|video|vision|search|embedding|chat|moderation)(?:[-_.]|$)", RegexOptions.IgnoreCase)) return false;
        if (type == "language") return true;
        return provider switch
        {
            "openai" => Regex.IsMatch(id, @"^(gpt-(4\.1|4o|[56](?:\.\d+)?)|o[134])(?:$|-)", RegexOptions.IgnoreCase),
            "anthropic" => id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase),
            _ => !Regex.IsMatch(id, @"(?:^|[-_./])(embed|embeddings?|rerank(?:er)?|realtime|transcribe|transcription|tts|stt|moderation)(?:[-_./]|$)", RegexOptions.IgnoreCase)
        };
    }

    public async IAsyncEnumerable<string> StreamChatAsync(ChatProtocol protocol, CatalogItem model, Conversation conversation,
        [EnumeratorCancellation] CancellationToken cancellationToken, RequestContext? context = null, ReplyAccumulator? reply = null,
        string? instructions = null, ChatToolChoice toolChoice = ChatToolChoice.Automatic,
        IReadOnlyDictionary<string, JsonObject>? providerSettings = null, Action? onProgress = null, ChatReasoningLevel reasoning = ChatReasoningLevel.Default,
        Func<ChatToolApproval, CancellationToken, Task<bool>>? approveTool = null, ChatMcpTurn? modelContext = null,
        LocalToolContext? toolContext = null, ToolOutputPreferences? toolOutput = null, Action<bool>? onLocalToolActivity = null, ChatSkillTurn? skills = null,
        ChatToolPolicy? toolPolicy = null, IReadOnlyList<Streaik.Vercel.Models.UIMessage>? preparedFiles = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (conversation.Target != ChatTarget.Direct || Resolve(model, protocol) is not { } target)
            throw new ClientFailure("This model does not support the selected Direct route.");
        if (toolChoice == ChatToolChoice.None || toolContext is null) modelContext = null;
        if (modelContext is not null) context = modelContext.Apply(context);
        IReadOnlyList<LocalTool> tools = toolChoice == ChatToolChoice.None || toolContext is null ? [] : (modelContext?.Tools ?? [])
            .Concat(skills?.ClientTools ?? []).Where(tool => !tool.RequiresGatewayApproval).DistinctBy(tool => tool.Name, StringComparer.Ordinal).ToArray();
        var options = ChatProviderSettings.Prepare(ChatTarget.Direct, protocol, model.Id, providerSettings);
        var persistent = protocol == ChatProtocol.Responses && OpenAIChatOptions.HasPersistent(options);
        var videoMode = protocol == ChatProtocol.Responses ? VideoReadWire.Mode(options) : null;
        var clientVideo = videoMode == "client" && toolContext is not null && toolChoice != ChatToolChoice.None;
        var editor = EditorTools.Native(protocol, options, toolChoice != ChatToolChoice.None && toolContext is not null);
        tools = EditorTools.WithNative(tools, editor);
        tools = MemoryTools.WithNative(tools, MemoryTools.Native(protocol, options, toolChoice != ChatToolChoice.None && toolContext is not null));
        if (toolContext is not null) toolContext = toolContext with { MemoryImages = MemoryTools.SupportsImages(protocol, model.Id) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!persistent) deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        await using var asyncTools = ClientAsyncToolRun.Eligible(modelContext, protocol, model.Id)
            ? new ClientAsyncToolRun(protocol, model.Id, modelContext!, conversation, token) : null;
        if (asyncTools is not null)
        {
            if (tools.Any(tool => tool.Name == asyncTools.WaitName)) throw new ClientFailure("The Wait name conflicts with a local tool.");
            tools = [.. tools, asyncTools.WaitTool()];
        }
        var definitions = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var nativeModel = model.Id[(model.Id.IndexOf('/') + 1)..];
        var url = new Uri(target.Base, protocol.Path());
        var supportsMcp = approveTool is not null && protocol == ChatProtocol.Responses && target.Profile.Id == "openai"
            && url.AbsoluteUri == "https://api.openai.com/v1/responses";
        if (supportsMcp || tools.Count != 0 || videoMode is not null || persistent) reply ??= new ReplyAccumulator(model, ChatTarget.Direct, _clock.GetUtcNow());
        var seen = reply is not null ? LocalToolWire.Invocations(conversation.Messages.SelectMany(message => message.Parts))
            .Select(part => part.ToolCallId).ToHashSet(StringComparer.Ordinal) : [];
        var policy = toolPolicy?.Normalized().ForTools(tools) ?? new ChatToolPolicy();
        var progress = toolChoice != ChatToolChoice.None && policy.IsConfigured ? new ChatToolProgress(policy, seen) : null;
        var effectiveChoice = policy.EffectiveChoice(toolChoice, definitions.Keys);
        var count = 0;
        List<ResponsesMcp.Decision> decisions = [];
        for (var round = 0; ; round++)
        {
            var mcp = supportsMcp ? new ResponsesMcp(gateway: false) : null;
            var native = tools.Count != 0 ? new NativeToolCalls(protocol, editor?.Name == EditorTools.ApplyPatch, asyncTools is not null) : null;
            var roundChoice = progress?.Stopped == true ? ChatToolChoice.None : effectiveChoice;
            var outgoing = ChatAttachments.ForRequest(conversation, preparedFiles);
            var video = videoMode is null && !persistent ? null : new VideoReadWire(outgoing, model.Id, videoMode, persistent);
            var payload = ChatWire.Request(protocol, nativeModel, video?.PrepareNative() ?? outgoing, context, instructions, roundChoice, tools, toolOutput,
                replayTools: tools.Count != 0 || modelContext?.ResourceReplayScope is not null, replayModel: model.Id,
                deferredToolNames: modelContext?.DeferredNames(protocol, model.Id), resourceReplayScope: modelContext?.ResourceReplayScope);
            // Don't assume every OpenAI-compatible endpoint accepts stream_options.
            if (payload is ChatCompletionOptions completion && target.Profile.Id is "openai" or "openrouter")
                completion.StreamOptions = new() { IncludeUsage = true };
            if (options is not null) payload = ChatWire.WithProviderSettings(payload, protocol, options, direct: true);
            payload = ChatWire.WithReasoning(payload, protocol, reasoning);
            if (modelContext is not null) payload = modelContext.AddClientOptions(payload, protocol, model.Id);
            payload = ClientAsyncToolRun.Configure(payload, protocol, model.Id, modelContext);
            if (mcp is not null) payload = ResponsesMcp.Replay(payload, conversation, url.AbsoluteUri, model.Id, gateway: false, decisions);
            if (roundChoice == ChatToolChoice.Required) payload = ChatWire.WithRequiredToolChoice(payload, protocol);
            if (video is not null) payload = video.Native(payload);
            if (protocol == ChatProtocol.Messages && target.Profile.Id == "abliteration") payload = ChatWire.AbliterationMessagesReplay(payload);
            var stream = ReadRoundAsync(payload, mcp, native, video, token);
            if (decisions.Any(decision => decision.Approved)) stream = ChatEventStream.ConfirmApprovalOutcome(stream, token);
            await foreach (var delta in stream) yield return delta;
            decisions.Clear();
            if (reply is null) yield break;
            mcp?.SaveCompleted(reply, url.AbsoluteUri, model.Id);
            if (progress?.Stopped == true) yield break;
            var requests = mcp?.Requests() ?? [];
            if (native is not null) foreach (var part in native.Completed()) reply.Apply(part);
            var calls = LocalToolWire.Invocations(reply.Snapshot(true).Parts)
                .Where(part => part.ProviderExecuted != true && part.State == "input-available"
                    && (native is not null || clientVideo && VideoReadWire.IsClientCall(part))).ToArray();
            if (requests.Length + calls.Length == 0 && asyncTools?.Pending != true) yield break;
            count += requests.Length + calls.Length;
            if (round >= 8 || count > 32 || requests.Length + calls.Length > NativeToolCalls.MaxCalls)
                throw new ClientFailure("The reply reached its tool limit.");
            foreach (var call in calls)
                if (call.ToolCallId is not { Length: > 0 and <= 256 } id || !seen.Add(id)
                    || !(clientVideo && VideoReadWire.IsClientCall(call) || definitions.ContainsKey(LocalToolWire.Name(call)))
                    || call.Input is not JsonElement { ValueKind: JsonValueKind.Object })
                    throw new ClientFailure("The provider did not return a valid request for an enabled local tool.");
            foreach (var pending in requests)
            {
                if (!seen.Add(pending.Id)) throw new ClientFailure("The service repeated an MCP approval request.");
                pending.Display(reply!);
            }
            onProgress?.Invoke();
            var earlier = asyncTools?.EarlierIds();
            var nativeItems = asyncTools?.Capture(native, reply) ?? default;
            asyncTools?.ValidateBatch(nativeItems, calls);
            Streaik.Vercel.Models.ToolInvocationPart? wait = null;
            foreach (var call in calls)
            {
                token.ThrowIfCancellationRequested();
                if (clientVideo && VideoReadWire.IsClientCall(call))
                {
                    var result = await VideoReadWire.ReadAsync(conversation, reply.Snapshot(true), call, toolContext!, token);
                    reply.SetLocalToolResult(call.ToolCallId, result, null, protocol);
                    onProgress?.Invoke();
                    continue;
                }
                var tool = definitions[LocalToolWire.Name(call)];
                if (asyncTools is not null && tool.Name == asyncTools.WaitName)
                {
                    if (wait is not null) throw new ClientFailure("The provider returned more than one Wait call.");
                    wait = call;
                    continue;
                }
                var input = (JsonElement)call.Input!;
                string? handle = null;
                var launch = asyncTools is not null && !tool.NativeTool && !MemoryTools.IsMemory(tool.Name) && asyncTools.WantsAsync(call, nativeItems);
                if (launch) input = asyncTools!.ExecutionInput(call, out handle);
                if (tool.RequiresReview && (approveTool is null || !await approveTool(new(tool.DisplayName ?? tool.Name, input, tool.Source), token)))
                {
                    reply.SetLocalToolResult(call.ToolCallId, null, "The user declined the tool call.", protocol);
                    asyncTools?.Final(call, null, "The user declined the tool call.");
                    continue;
                }
                if (launch)
                {
                    asyncTools!.Launch(call, handle, ct => LocalPlugins.ExecuteAsync(tool, input, toolContext!, ct), reply);
                    continue;
                }
                onLocalToolActivity?.Invoke(true);
                try
                {
                    EditorMarkdown? preview = null;
                    var (output, error) = await LocalPlugins.ExecuteAsync(tool, input, toolContext!, token, value => preview = value);
                    reply.SetLocalToolResult(call.ToolCallId, output, error, protocol, preview);
                    asyncTools?.Final(call, output, error);
                }
                finally { onLocalToolActivity?.Invoke(false); }
                onProgress?.Invoke();
            }
            if (asyncTools is not null)
                await asyncTools.CollectAsync(wait, calls.Length == 0 || wait is not null && (protocol == ChatProtocol.Responses || calls.Length == 1), earlier!, reply);
            foreach (var pending in requests)
            {
                token.ThrowIfCancellationRequested();
                var approved = await approveTool!(pending.Review, token);
                token.ThrowIfCancellationRequested();
                reply!.SetToolDecision(pending.Id, approved);
                decisions.Add(new(pending, approved));
                onProgress?.Invoke();
            }
            // Count completed calls only after every result and approval in the round has been recorded.
            var stopped = progress?.Observe(reply.Snapshot(true).Parts, asyncTools) == true;
            if (asyncTools is not null)
            {
                if (stopped) await asyncTools.DrainAsync(reply);
                asyncTools.Save(nativeItems, reply);
            }
            conversation.Messages.Add(reply!.Snapshot(true));
            reply.Reset();
            onProgress?.Invoke();
        }

        async IAsyncEnumerable<string> ReadRoundAsync(object payload, ResponsesMcp? mcp, NativeToolCalls? native, VideoReadWire? video,
            [EnumeratorCancellation] CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            { Content = JsonContent.Create(payload, payload.GetType(), options: PortableConversations.Json) };
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (protocol == ChatProtocol.Messages && modelContext?.DeferredNames(protocol, model.Id).Length > 0)
                ChatWire.AddAnthropicSearchHeader(request);
            AddAuth(request, target.Profile.Id, protocol, options?.Headers);
            var metrics = reply is null ? null : new DirectChatMetrics(protocol, target.Profile, model.Id, _clock);
            var limit = protocol == ChatProtocol.Messages ? options?.MaxResumptions : null;
            var resume = limit is not null ? AnthropicResumption.Sender(request, SendAsync) : null;
            using var response = await SendAsync(request, ct);
            var projected = resume is not null && limit is { } count
                ? AnthropicResumption.RunAsync(response, protocol, payload, count, resume, reply, ct) : null;
            await foreach (var delta in ChatEventStream.ReadAsync(response, protocol, reply, item =>
            {
                metrics?.Observe(item);
                mcp?.Observe(item);
                native?.Apply(item);
                if (reply is not null) video?.Observe(reply, item);
            }, onProgress, ct, direct: true, projected: projected)) yield return delta;
            if (reply is not null) metrics!.Complete(reply);
        }
    }

    private void AddAuth(HttpRequestMessage request, string provider, ChatProtocol? protocol = null, IReadOnlyDictionary<string, string>? settings = null)
    {
        if (_getKey(provider) is not { Length: > 0 } key) throw new ClientFailure("Add the selected provider’s key in Settings → API keys.");
        if (provider == "anthropic") request.Headers.Add("x-api-key", key);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (provider == "anthropic" || protocol == ChatProtocol.Messages)
        {
            var version = settings?.GetValueOrDefault(AnthropicChatOptions.VersionHeader) ?? "2023-06-01";
            request.Headers.Add(AnthropicChatOptions.VersionHeader, version);
            if (provider == "anthropic" && settings?.GetValueOrDefault(AnthropicChatOptions.BetaHeader) is { } beta)
                request.Headers.Add(AnthropicChatOptions.BetaHeader, beta);
        }
        if (provider == "openai" && protocol == ChatProtocol.Responses && settings?.GetValueOrDefault("OpenAI-Beta") is { } openAiBeta)
            request.Headers.Add("OpenAI-Beta", openAiBeta);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        var code = response.StatusCode;
        response.Dispose();
        throw new ClientFailure(code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? "The provider rejected this key or does not grant access to the selected model."
            : $"The Direct provider request failed (HTTP {(int)code}).");
    }

    private static JsonElement Value(JsonElement value, string field) => PortableConversations.Value(value, field);
    private static string? Text(JsonElement value, string field) => PortableConversations.String(value, field);
    private static int? TokenLimit(JsonElement value, string field) => Value(value, field) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var limit) && limit > 0 ? limit : null;

    public void Dispose() => _http.Dispose();
}
