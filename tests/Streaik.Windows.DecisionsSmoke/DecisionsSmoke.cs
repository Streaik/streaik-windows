using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Streaik.Windows;

public partial class App : Application
{
    internal const string DisplayName = "Streaik Decisions Smoke", ExecutableName = "Streaik.Windows";
    internal static string? BuildStamp => null;
    internal static AppAgentCatalog LoadAppAgents()
    {
        using var resource = typeof(App).Assembly.GetManifestResourceStream("Streaik.AppAgents.json")!;
        return AppAgentCatalog.Read(resource);
    }
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var result = Path.Combine(AppContext.BaseDirectory, "decisions-smoke-result.txt");
        try
        {
            var window = new MainWindow();
            window.Activate();
            var agentsOnly = Environment.GetCommandLineArgs().Contains("--agents-only", StringComparer.Ordinal);
            var contextOnly = Environment.GetCommandLineArgs().Contains("--context-only", StringComparer.Ordinal);
            var chatSettingsOnly = Environment.GetCommandLineArgs().Contains("--chat-settings-only", StringComparer.Ordinal);
            var dictationOnly = Environment.GetCommandLineArgs().Contains("--dictation-only", StringComparer.Ordinal);
            var clipboardOnly = Environment.GetCommandLineArgs().Contains("--clipboard-only", StringComparer.Ordinal);
            var speechOnly = Environment.GetCommandLineArgs().Contains("--speech-only", StringComparer.Ordinal);
            var previewOnly = Environment.GetCommandLineArgs().Contains("--speech-preview-only", StringComparer.Ordinal);
            var providersOnly = Environment.GetCommandLineArgs().Contains("--providers-only", StringComparer.Ordinal);
            var providerMapOnly = Environment.GetCommandLineArgs().Contains("--provider-map-only", StringComparer.Ordinal);
            var filesOnly = Environment.GetCommandLineArgs().Contains("--files-only", StringComparer.Ordinal);
            var chatParityOnly = Environment.GetCommandLineArgs().Contains("--chat-parity-only", StringComparer.Ordinal);
            var chatUiOnly = Environment.GetCommandLineArgs().Contains("--chat-ui-only", StringComparer.Ordinal);
            var modelContextOnly = Environment.GetCommandLineArgs().Contains("--model-context-settings-only", StringComparer.Ordinal);
            var composerSkillsOnly = Environment.GetCommandLineArgs().Contains("--composer-skills-only", StringComparer.Ordinal);
            var favoritePickerOnly = Environment.GetCommandLineArgs().Contains("--favorite-picker-only", StringComparer.Ordinal);
            var runsOnly = Environment.GetCommandLineArgs().Contains("--conversation-runs", StringComparer.Ordinal);
            if (runsOnly) await window.RunConversationSmokeAsync();
            else if (favoritePickerOnly) await window.RunFavoritePickerSmokeAsync();
            else if (composerSkillsOnly) await window.RunComposerSkillsSmokeAsync();
            else if (modelContextOnly) await window.CheckModelContextSettingsAsync();
            else if (chatUiOnly) await window.RunChatUiSmokeAsync();
            else if (chatParityOnly) await window.RunChatParitySmokeAsync();
            else if (providersOnly || providerMapOnly) await window.RunProviderDetailsSmokeAsync(providerMapOnly);
            else if (filesOnly) await window.RunFilesSmokeAsync();
            else if (speechOnly) await window.RunSpeechSmokeAsync();
            else if (previewOnly) await window.RunSpeechPreviewSmokeAsync();
            else await window.RunDecisionsSmokeAsync(agentsOnly, contextOnly, chatSettingsOnly, dictationOnly, clipboardOnly);
            window.Close();
            File.WriteAllText(result, runsOnly ? "Windows concurrent conversations and detached approval passed."
                : favoritePickerOnly ? "Windows favorites picker reflow and close passed."
                : composerSkillsOnly ? "Windows composer Skills and Plugins passed." : modelContextOnly ? "Windows Model Context settings passed."
                : chatUiOnly ? "Windows chat selectors, welcome padding and decision dialogs passed."
                : chatParityOnly ? "Windows welcome spacing, native tool badges and reply attachments passed."
                : providerMapOnly ? "Windows provider map passed." : providersOnly ? "Windows provider details passed."
                : filesOnly ? "Windows Files tabs, cards and folder affordance passed."
                : previewOnly ? "Windows speech previews and settings passed."
                : speechOnly ? "Windows audio card UI, image prompts, and chat voice startup passed." : clipboardOnly ? "Windows composer clipboard passed." : dictationOnly ? "Windows dictation passed." : chatSettingsOnly ? "Windows chat settings passed." : contextOnly ? "Windows chat context passed." : agentsOnly
                ? "Windows agent dialogs passed."
                : "Agent dialogs, model picking, agent directory and execution routes, Decisions, chat reasoning, attachments, progress, skill badges, copy actions, Context, images, videos, and tool approvals passed.");
            Environment.Exit(0);
        }
        catch (Exception error)
        {
            File.WriteAllText(result, error.ToString());
            Environment.Exit(1);
        }
    }
}

// No external services or real profile credentials. Exercise the production window with fixture responses.
internal sealed class Edition : IEditionSession
{
    internal static readonly string Id = "decisions-smoke-" + Guid.NewGuid().ToString("N");
    internal const string Luna = "openai/gpt-6-luna", Terra = "openai/gpt-6.1-terra";
    internal const string ProviderSkill = "openai/skill_fixture", MissingSkill = "openai/skill_missing";
    internal const string ImageWinner = "openai/gpt-image-2.6-sunburst", ImageOther = "google/imagen-fixture";
    internal const string VideoWinner = "google/veo-fixture", VideoOther = "openai/video-fixture";
    internal const string RecordedDictation = "openai/gpt-transcribe", LiveDictation = "openai/gpt-live-transcribe";
    private readonly HttpClient _http;
    internal readonly List<string> Calls = [];
    internal readonly List<string> ImageCalls = [];
    internal string? LastImagePrompt;
    internal readonly List<string> VideoCalls = [];
    internal readonly List<string> TranscriptionCalls = [];
    internal readonly TaskCompletionSource SpeechRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly System.Collections.Concurrent.ConcurrentQueue<(string Model, string Text)> SpeechPreviews = new();
    internal readonly TaskCompletionSource VoiceRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource FinishVideo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly List<JsonElement> ApprovalRequests = [];
    internal string? LastReplyEffort { get; private set; }
    internal TaskCompletionSource? HoldFirstDecision { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource? HoldReply { get; set; }
    public string Profile => "fixture";
    public string AccountLabel => "Fixture";
    public RequestUserIdentity? UserIdentity => null;
    public StreaikApi Gateway { get; }
    private readonly StreaikApi _agents;
    private readonly StreaikApi _localAgents;
    private readonly Preferences _preferences;
    internal bool RunAgentsLocally { get; set; }
    internal bool AgentDetailsUnavailable { get; set; }
    internal readonly List<JsonElement> LocalAgentRequests = [];
    public StreaikApi? Agents => OffersAgents ? RunAgentsLocally ? _localAgents : _agents : null;
    public StreaikApi? AgentDirectory => _agents;
    public RouteAvailability Routes => RouteAvailability.Resolve(_preferences, false, false, true, true);
    internal bool OffersGateway => true;
    internal bool OffersAgents => Routes.Has(InferenceRoute.CloudAgents);

    public Uri? RouteUrl(InferenceRoute route) => route switch
    {
        InferenceRoute.CloudGateway => new("https://fixture.invalid/gateway/"),
        InferenceRoute.CloudAgents => new("https://fixture.invalid/agents/"),
        _ => null
    };
    public InferenceRoute SelectedRoute(ChatTarget target) => Routes.Select(false, true, target);
    public StreaikApi? RouteApi(InferenceRoute route) => route == InferenceRoute.CloudGateway ? Gateway
        : route == InferenceRoute.CloudAgents ? Agents : null;

    public Edition(string directory, Preferences preferences)
    {
        _preferences = preferences;
        _http = new(new FixtureHandler(this));
        Gateway = new(_http, RouteUrl(InferenceRoute.CloudGateway)!, (_, _, _) => ValueTask.CompletedTask);
        _agents = new(_http, RouteUrl(InferenceRoute.CloudAgents)!, (_, _, _) => ValueTask.CompletedTask);
        _localAgents = new(_http, new Uri("https://fixture.invalid/local-agents/"), (_, _, _) => ValueTask.CompletedTask);
        var state = new LocalState(directory);
        state.ChangeSkills(Profile, items => LocalSkills.SaveVersion(items, new("local-fixture", "Local fixture skill.", "Write a summary.", "", "", "", [])));
        state.SaveChatSkillPreferences(Profile, Gateway.SkillGatewayScope, new(SkillExecution.Hosted, [ProviderSkill, MissingSkill]));
    }

    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    internal Task SignInAsync(CancellationToken token) => Task.CompletedTask;
    internal Task SignOutAsync() => Task.CompletedTask;
    public void Dispose()
    {
        _http.Dispose();
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Streaik", "Windows", Id);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class FixtureHandler(Edition fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/gateway/v1/models") return Response("""
                {"data":[{"id":"openai/gpt-6-luna","name":"Luna","type":"language","context_window":100},
                {"id":"openai/gpt-6.1-terra","name":"Terra","type":"language","context_window":6,"max_tokens":3},
                {"id":"fireworks/accounts/team/model","type":"language"},
                 {"id":"openai/gpt-image-2.6-sunburst","name":"Sunburst Image","type":"image"},
                 {"id":"google/imagen-fixture","type":"image"},
                 {"id":"google/veo-fixture","name":"Veo Fixture","type":"video"},
                  {"id":"openai/video-fixture","name":"Other Video","type":"video"},
                 {"id":"openai/gpt-transcribe","type":"transcription","tags":["realtime"]},
                 {"id":"openai/gpt-live-transcribe","type":"transcription","tags":["realtime"]},
                {"id":"openai/gpt-6-luna","name":"Decision model","type":"decision"}]}
                """);
            if (path == "/agents/v1/models") return Response("""
                {"data":[{"id":"alpha","name":"Fixture Alpha"},{"id":"beta","name":"Fixture Beta"}]}
                """);
            if (path == "/gateway/v1/skills") return Response("""
                {"data":[{"id":"openai/skill_fixture","name":"Provider fixture","description":"Summarize text."}],"has_more":false}
                """);
            if (path is "/agents/v1/models/alpha" or "/agents/v1/models/beta")
            {
                if (fixture.AgentDetailsUnavailable) return new(HttpStatusCode.ServiceUnavailable);
                var id = path.Split('/')[^1];
                return Response(JsonSerializer.Serialize(new { id, agent = new
                {
                    name = id, description = "Fixture agent", instructions = $"Use {id} instructions.",
                    models = new[] { new { id = Luna, type = "decision" }, new { id = Luna, type = "language" }, new { id = Terra, type = "language" } }
                } }));
            }
            if (path == "/gateway/api/videos/google/Fixture_1" && request.Method == HttpMethod.Get)
            {
                fixture.VideoCalls.Add("poll");
                await fixture.FinishVideo.Task.WaitAsync(token);
                return Response("""{"status":"completed","videos":[{"type":"binary","mediaType":"video/mp4","data":"AQID"}]}""");
            }
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            if (path == "/gateway/api/speech" && body.GetProperty("model").GetString() is
                ("mistral/voxtral-mini-tts-3-0/en_paul_neutral" or "astica/fixture-voice") and var previewModel)
            {
                if (body.TryGetProperty("voice", out _) || body.TryGetProperty("outputFormat", out _))
                    throw new InvalidOperationException("Catalog preview must not override the published voice or audio format.");
                fixture.SpeechPreviews.Enqueue((previewModel, body.GetProperty("text").GetString()!));
                return Response(JsonSerializer.Serialize(new { audio = new {
                    base64 = Convert.ToBase64String(MainWindow.Silence()), format = "wav", mediaType = "audio/wav" } }));
            }
            if (path == "/gateway/api/speech" || path == "/gateway/api/realtime/token/" + RealtimeChatModels.Robotics)
            {
                (path.EndsWith("/speech", StringComparison.Ordinal) ? fixture.SpeechRequested : fixture.VoiceRequested).TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            if (path is "/gateway/api/transcriptions" or "/gateway/api/transcriptions/stream")
            {
                if (!body.GetProperty("model").ValueEquals(RecordedDictation) || !body.GetProperty("audio").GetBytesFromBase64().AsSpan(0, 4).SequenceEqual("RIFF"u8))
                    throw new InvalidOperationException("Dictation did not send the selected model and WAV audio.");
                fixture.TranscriptionCalls.Add(path);
                return path.EndsWith("/stream", StringComparison.Ordinal)
                    ? Response("data: {\"type\":\"transcript-delta\",\"delta\":\"dictated\"}\n\nevent: finish\ndata: {\"text\":\"dictated\"}\n\n", "text/event-stream")
                    : Response("""{"text":"dictated","segments":[]}""");
            }
            if (path == "/local-agents/api/chat")
            {
                fixture.LocalAgentRequests.Add(body.Clone());
                return Response("data: {\"type\":\"text-delta\",\"id\":\"reply\",\"delta\":\"Local agent reply\"}\n\ndata: {\"type\":\"finish\"}\n\n", "text/event-stream");
            }
            if (path == "/gateway/v1/decisions")
            {
                if (body.TryGetProperty("reasoning", out _)) throw new InvalidOperationException("Chat reasoning leaked to a selector.");
                var question = body.GetProperty("questions")[0];
                var choices = question.GetProperty("choices").EnumerateArray().Select(choice => choice.GetProperty("value").GetString()).ToArray();
                var image = choices.Contains(ImageWinner) && choices.Contains(ImageOther);
                var video = choices.Contains(VideoWinner) && choices.Contains(VideoOther);
                var winner = image ? ImageWinner : video ? VideoWinner : choices.Contains("remote:beta") ? "remote:beta" : choices.Contains("/v1/responses") ? "/v1/responses" : Terra;
                if (image) fixture.ImageCalls.Add("decision");
                else if (video) fixture.VideoCalls.Add("decision");
                else fixture.Calls.Add(winner);
                if (fixture.HoldFirstDecision is { } gate) await gate.Task.WaitAsync(token);
                if (winner == "/v1/responses")
                {
                    using var input = JsonDocument.Parse(body.GetProperty("input").GetString()!);
                    if (!input.RootElement.GetProperty("model").ValueEquals(Terra)) throw new InvalidOperationException("Protocol decision did not use the model winner.");
                }
                return Response(JsonSerializer.Serialize(new { answers = new[] { new { type = "choice", name = "chat_model", choice = winner } } }));
            }
            if (path == "/gateway/v1/responses" && body.GetProperty("model").ValueEquals(Terra))
            {
                fixture.LastReplyEffort = body.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString() : null;
                fixture.Calls.Add("reply");
                if (fixture.HoldReply is { } gate) await gate.Task.WaitAsync(token);
                var text = body.GetRawText().Contains("Use beta instructions.") ? "Beta reply" : "Terra reply";
                const string complete = """{"type":"response.completed","response":{"usage":{"input_tokens":5,"output_tokens":2},"metadata":{"gateway":{"cost":0,"ttft":0.25,"tps":8}}}}""";
                return Response($$"""
                    data: {"type":"response.output_text.delta","item_id":"reply","output_index":0,"content_index":0,"delta":"{{text}}"}

                    data: {{complete}}

                    [DONE]
                    
                    """, "text/event-stream");
            }
            if (path == "/gateway/api/chat")
            {
                fixture.ApprovalRequests.Add(body.Clone());
                if (fixture.HoldReply is { } held) await held.Task.WaitAsync(token);
                if (body.GetRawText().Contains("Composer plugin fixture", StringComparison.Ordinal))
                    return Response("data: {\"type\":\"text-delta\",\"id\":\"reply\",\"delta\":\"Plugin fixture complete\"}\n\ndata: {\"type\":\"finish\"}\n\n", "text/event-stream");
                if (body.GetRawText().Contains("approval-from-gateway", StringComparison.Ordinal))
                    return Response("data: {\"type\":\"text-delta\",\"id\":\"reply\",\"delta\":\"Review complete\"}\n\ndata: {\"type\":\"finish\"}\n\n", "text/event-stream");
                return Response("""
                    data: {"type":"tool-input-available","toolCallId":"review","toolName":"streaik_mcp_result_review","dynamic":true,"providerExecuted":true,"input":{"sku":"A1"},"toolMetadata":{"mcpReviewOutput":{"stock":7}}}

                    data: {"type":"tool-approval-request","toolCallId":"review","approvalId":"approval-from-gateway","approvalDescriptor":{"name":"lookup","server":"inventory"}}

                    data: {"type":"finish","finishReason":"tool-calls"}
                    """ + "\n\n", "text/event-stream");
            }
            if (path == "/gateway/api/images")
            {
                var model = body.GetProperty("model").GetString()!;
                fixture.ImageCalls.Add(model);
                if (body.TryGetProperty("prompt", out var prompt) && prompt.ValueKind == JsonValueKind.String) fixture.LastImagePrompt = prompt.GetString();
                const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aJwAAAABJRU5ErkJggg==";
                return Response(JsonSerializer.Serialize(new { images = new[] { png }, warnings = Array.Empty<string>(),
                    response = new { modelId = model, timestamp = "2026-12-05T17:21:00Z" } }));
            }
            if (path == "/gateway/api/videos" && request.Method == HttpMethod.Post)
            {
                var model = body.GetProperty("model").GetString()!;
                fixture.VideoCalls.Add(model);
                return fixture.VideoCalls.Count(call => call == VideoWinner) == 1
                    ? Response("""{"operation":"google/Fixture_1"}""")
                    : new(HttpStatusCode.TooManyRequests);
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }

        private static HttpResponseMessage Response(string text, string type = "application/json") => new(HttpStatusCode.OK)
            { Content = new StringContent(text, Encoding.UTF8, type) };
    }
}

public sealed partial class MainWindow
{
    internal async Task RunConversationSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count != 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        _appAgentChoices[AppAgentRole.ConversationName] = new(false);
        ResetWelcome();
        _preferences.ToolChoice = ChatToolChoice.Automatic;
        _preferences.DecisionEndpoint = DecisionEndpoint.Off;
        Layout.IsPaneOpen = true;
        StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
        SelectRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
        _prompt.Text = "Background review";
        await WaitFor(() => _send.IsEnabled);
        var before = _edition.ApprovalRequests.Count;
        var firstGate = _edition.HoldReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = SendAsync();
        await WaitFor(() => first.IsCompleted || _edition.ApprovalRequests.Count == before + 1);
        Check(!first.IsCompleted, $"First request failed: {_status}");
        var chat = _conversation;
        await SendAsync();
        Check(_runs.Active.Count() == 1, "A second send started while the first was running.");
        ResetConversation();
        ShowPage("chat");
        _modelCandidates = [Edition.Terra];
        RefreshChatControls();
        _prompt.Text = "Independent reply";
        await WaitFor(() => _send.IsEnabled);
        _edition.HoldReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = SendAsync();
        await WaitFor(() => second.IsCompleted || _edition.ApprovalRequests.Count == before + 2);
        Check(!second.IsCompleted, $"Second request failed: {_status}");
        int Spinners() => HistoryItems.Children.OfType<Button>().Count(button => button.Content is Grid grid &&
            grid.Children[1] is ProgressRing { IsActive: true });
        Check(_runs.Active.Count() == 2 && Spinners() == 2, $"Expected two running chats, got {_runs.Active.Count()} runs and {Spinners()} spinners.");
        firstGate.SetResult();
        await WaitFor(() => _runs.Find(chat.Id)?.WaitingForInput == true);
        Check(_settingsDialog is null && Spinners() == 1,
            "The detached approval should replace its spinner without prompting over the second chat.");
        await StopChatReplyAsync();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        _edition.HoldReply = null;
        Check(!first.IsCompleted && _turn is null, "Stop targeted a different conversation.");
        var row = HistoryItems.Children.OfType<Button>().Single(button => Equals(ToolTipService.GetToolTip(button), chat.Title));
        Check(row.Content is Grid grid && grid.Children[1] is FluentIcons.WinUI.FluentIcon { Icon: FluentIcons.Common.Icon.Important },
            "A pending approval should show the exclamation icon.");
        await WaitFor(() => row.IsLoaded);
        Invoke(row);
        await WaitFor(() => _settingsDialog is { IsLoaded: true });
        Check(_conversation == chat && _liveComposerReply is not null && _edition.ApprovalRequests.Count == before + 2,
            "Reopening must bind the live reply without another request.");
        Invoke(DecisionButtons(_settingsDialog!)[1]);
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Check(!_runs.Active.Any() && _edition.ApprovalRequests.Count == before + 3 && PortableConversations.Text(chat.Messages[^1]) == "Review complete",
            "The pending approval should resume once and clean up its run.");

        ResetConversation();
        _modelCandidates = [Edition.Terra];
        _scheduleDraft = new(ScheduleFrequency.Hourly, DateTime.Now.AddHours(1), TimeZoneInfo.Local);
        _prompt.Text = "Scheduled background review";
        RefreshChatControls();
        var id = _conversation.Id;
        Check(_composerActionIcon.Icon == FluentIcons.Common.Icon.Timer, "Expected the timer action.");
        await SendAsync();
        await WaitFor(() => _storedHistory?.Any(item => item.Id == id) == true);
        var saved = _storedHistory!.Single(item => item.Id == id);
        var upcoming = HistoryItems.Children.OfType<Button>().Single(button => Equals(ToolTipService.GetToolTip(button), saved.Title));
        Check(upcoming.Content is Grid scheduledRow && scheduledRow.Children[1] is FluentIcons.WinUI.FluentIcon { Icon: FluentIcons.Common.Icon.Timer },
            "An idle scheduled conversation should show the timer in its history row.");
        Check(saved.Messages.Count == 1 && _conversation.Id != id && DraftSchedule is null && _edition.ApprovalRequests.Count == before + 3,
            "Scheduling should save one opening message and leave a new draft without dispatching.");
        _prompt.Text = "Leave this draft alone";
        // Simulate reopening after missing several hours.
        var due = new Conversation { Schedule = new ConversationSchedule(ScheduleFrequency.Hourly, DateTime.Now.AddHours(-4), TimeZoneInfo.Local).ToString(),
            ScheduleRoute = saved.ScheduleRoute, Model = saved.Model, Messages = saved.Messages };
        await _conversationLibrary!.SaveAsync(due, _lifetime.Token);
        _edition.HoldReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RefreshHistory();
        await WaitFor(() => _edition.ApprovalRequests.Count == before + 4);
        CheckSchedules();
        var running = _runs.Find(due.Id)!;
        Check(running.Conversation.Messages.Count == 1 && running.Conversation.ScheduleLast is not null &&
            _prompt.Text == "Leave this draft alone" && _runs.Active.Count() == 1, "A missed occurrence must reuse the opening prompt without stealing the composer.");
        running.Cancellation.Cancel();
        _edition.HoldReply.TrySetResult();
        await WaitFor(() => !_runs.Active.Any());
        _edition.HoldReply = null;
    }

    internal async Task RunChatParitySmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count != 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        ResetWelcome();
        SetStatus("");
        await WaitFor(() => _prompt.IsLoaded && _prompt.ActualHeight > 0);
        var toolChoice = _preferences.ToolChoice;
        _preferences.ToolChoice = ChatToolChoice.None;
        RefreshComposerMetadata(ActiveChatRoute);
        CheckWelcomeRows(_welcomeHeader);
        _preferences.ToolChoice = toolChoice;
        _state.SaveChatProviderSettings(_edition.Profile, new()
        {
            ["openai"] = JsonNode.Parse("""
                {"seed":0,"tools":[{"type":"shell","environment":{"type":"container_auto"}},
                 {"type":"web_search"},{"type":"image_generation"},{"type":"code_interpreter","container":{"type":"auto"}}]}
                """)!.AsObject(),
            ["anthropic"] = JsonNode.Parse("""{"tools":[{"name":"fixture_tool","type":"fixture_tool_20990101"}]}""")!.AsObject()
        });
        LoadChatProviderSettings(null);
        StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
        SelectRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
        var badges = _nativeToolBadges.Values.ToArray();
        Check(badges.All(badge => badge.Button.IsEnabled) && _contextBadgeScroll.Visibility == Visibility.Visible
            && badges.Select(badge => badge.Caption.Text).SequenceEqual(new[] { "Shell", "web_search", "image_generation", "code_interpreter" }),
            "Show translated tools or raw native types without a provider prefix.");
        Check(AutomationProperties.GetName(badges[0].Button) == "Remove OpenAI Shell from chat context",
            "The remove action still identifies the provider for assistive technology.");
        Check(badges.All(badge => badge.Button.Content is StackPanel content && content.Children[0] is Grid mark &&
            mark.Children[0] is IconElement && mark.Children[1] is ProviderLogo),
            "Native tool badges should use the provider logo with the wrench as a fallback.");
        await CheckWelcomeSpacingAsync();
        Invoke(badges[0].Button);
        await WaitFor(() => _nativeToolBadges.Count == 3);
        var saved = _state.ReadChatProviderSettings(_edition.Profile)["openai"];
        Check((int?)saved["seed"] == 0 && saved["tools"] is JsonArray { Count: 3 } remaining && (string?)remaining[0]?["type"] == "web_search",
            "Dismissing the badge should remove only that tool from the same saved settings as the form.");

        var anthropic = new CatalogItem("anthropic/fixture", "Fixture", null, [], "language");
        _models = _models.Append(anthropic).ToArray();
        StartCatalogChat(ChatTarget.Gateway, anthropic);
        SelectRoute(ChatTarget.Gateway, ChatProtocol.Messages);
        Check(_nativeToolBadges.Values.Single().Caption.Text == "fixture_tool_20990101",
            "An unknown tool should show only its native type, even if it has a different name.");

        _conversation = PortableConversations.Parse("""
            {"id":"attachment-fixture","messages":[{"id":"ask","role":"user","parts":[{"type":"text","text":"Save a file"}]},
              {"id":"tool","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"download_file","toolCallId":"download",
                "state":"output-available","output":{"structuredContent":{"uri":"urn:fixture:file","filename":"report.docx"},
                "content":[{"type":"resource","resource":{"uri":"urn:fixture:file","mimeType":"application/octet-stream","blob":"Yg=="}}]}}]},
              {"id":"final","role":"assistant","parts":[{"type":"file","mediaType":"image/png","filename":"plot.png","url":"data:image/png;base64,Yg=="}]}]}
            """);
        RenderTurns();
        SetChatProgress(Responding);
        Check(_welcomeHeader.Visibility == Visibility.Collapsed && _transcript.Visibility == Visibility.Visible
            && _chatProgress.Visibility == Visibility.Visible && Grid.GetRow(_dock) == 1,
            "Active chat should still place the composer below the transcript and show progress.");
        SetChatProgress(null);
        Check(_replyViews[0].Attachments.Visibility == Visibility.Collapsed, "The tool round should share the final reply's attachment menu.");
        var reply = _replyViews[1];
        Check(reply.Root.Visibility == Visibility.Visible && reply.Copy.Visibility == Visibility.Collapsed && reply.Body.Children.Count == 0
            && reply.Attachments.Visibility == Visibility.Visible && reply.Attachments.Content is IconElement
            && AutomationProperties.GetName(reply.Attachments) == L.Text("Attachments") && !_notice.IsOpen,
            "A file-only reply must expose an accessible paperclip without a placeholder or notice.");
        await WaitFor(() => reply.Attachments.IsLoaded && reply.Attachments.ActualWidth > 0);
        var menu = (MenuFlyout)reply.Attachments.Flyout;
        menu.ShowAt(reply.Attachments);
        await WaitFor(() => menu.IsOpen);
        Check(menu.Items.OfType<MenuFlyoutItem>().Select(item => item.Text).SequenceEqual(new[] { "report.docx", "plot.png" }),
            "The reply menu should list filenames from the MCP result and the file UI part.");
        menu.Hide();
    }

    internal async Task RunChatUiSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && !_connecting && _prompt.IsLoaded && _prompt.ActualHeight > 0);
        CheckPickerOrder(_model, _clearModel, _modelFavorite);
        CheckPickerOrder(_agentPicker, _clearAgent, _agentFavorite);
        Check(_welcomeHeader.Padding.Bottom == 22, "The welcome heading should have 22 DIP of padding below its content.");
        await CheckChatDecisionDialogsAsync();

        static void CheckPickerOrder(FrameworkElement picker, Button clear, SelectionFavoriteButton favorite)
        {
            var row = (Grid)picker.Parent;
            Check(Grid.GetColumn(picker) == 0 && Grid.GetColumn(clear) == 1 && Grid.GetColumn(favorite) == 2 &&
                row.Children.IndexOf(picker) + 1 == row.Children.IndexOf(clear) && row.Children.IndexOf(clear) + 1 == row.Children.IndexOf(favorite),
                "Chat should show and tab through the selector, clear, and favorite in that order.");
        }
    }

    private async Task CheckWelcomeSpacingAsync()
    {
        CheckWelcomeRows(_welcomeHeader, _composerMeta);
        SetStatus(Problem(new HttpRequestException()));
        CheckWelcomeRows(_welcomeHeader, _notice, _composerMeta);

        var viewport = AppWindow.Size;
        var wide = _dock.ActualWidth;
        AppWindow.Resize(new((int)(480 * Shell.XamlRoot.RasterizationScale), viewport.Height));
        await WaitFor(() => _dock.ActualWidth < wide);
        CheckWelcomeRows(_welcomeHeader, _notice, _composerMeta);

        using var request = new CancellationTokenSource();
        _welcomeRequest = request;
        RefreshWelcomeHeader();
        Check(_welcomeSkeleton.Visibility == Visibility.Visible, "The loading skeleton should keep the heading row.");
        CheckWelcomeRows(_welcomeHeader, _notice, _composerMeta);
        CancelPendingWelcome();
        SetStatus("");

        _chatAttachments.Add(new ChatFileAttachment("oversized.txt", "text/plain",
            (ChatAttachments.MaxFileMb + 1L) * ChatAttachments.BytesPerMb, _ => Task.FromResult(Stream.Null)));
        UpdateChatAttachmentBadges();
        CheckWelcomeRows(_welcomeHeader, _composerMeta, _attachmentStrip, _attachmentDraftNotice);
        _chatAttachments.Clear();
        UpdateChatAttachmentBadges();
        CheckWelcomeRows(_welcomeHeader, _composerMeta);
        AppWindow.Resize(viewport);
    }

    private void CheckWelcomeRows(params FrameworkElement[] abovePrompt)
    {
        Shell.UpdateLayout();
        FrameworkElement[] rows = [.. abovePrompt, _prompt, (FrameworkElement)_dock.Children.Last()];
        Check(Grid.GetRow(_dock) == 0 && _dock.VerticalAlignment == VerticalAlignment.Center &&
            rows.All(row => row.Visibility == Visibility.Visible && row.ActualHeight > 0), "Expected visible rows in the centered welcome dock.");
        for (var i = 1; i < rows.Length; i++)
        {
            var gap = Top(rows[i]) - Top(rows[i - 1]) - rows[i - 1].ActualHeight;
            Check(Math.Abs(gap - _dock.Spacing) < 1, $"Gap from {rows[i - 1].GetType().Name} to {rows[i].GetType().Name}: {gap}, expected {_dock.Spacing}.");
        }

        double Top(FrameworkElement row) => row.TransformToVisual(_dock).TransformPoint(new(0, 0)).Y;
    }

    internal async Task RunFavoritePickerSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && !_connecting && Shell.XamlRoot is not null);
        const string model = "google/gemini-3.8-flash-tts";
        _models = (CatalogItem[])[.. _models, new(model, "Speech fixture", null, ["google"], "speech")];
        _speechSelection = [model];
        var scale = Shell.XamlRoot.RasterizationScale;
        AppWindow.Resize(new((int)(920 * scale), (int)(720 * scale)));
        ShowPage("speech");
        await WaitFor(() => VideoVisuals<SelectionFavoriteButton>(PageHost).Any(button => button.IsLoaded));
        var original = VideoVisuals<SelectionFavoriteButton>(PageHost).Single();
        ShowPage("images");
        await WaitFor(() => !original.IsLoaded);
        ShowPage("speech");
        await WaitFor(() => VideoVisuals<SelectionFavoriteButton>(PageHost).Any(button => button.IsLoaded));

        var favorite = VideoVisuals<SelectionFavoriteButton>(PageHost).Single();
        var row = (Grid)favorite.Parent;
        var clear = row.Children.OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == L.Text("ClearSpeechModelSelection"));
        await WaitFor(() => double.IsFinite(row.MaxWidth) && FitsInClientArea(clear));
        var wide = row.MaxWidth;
        AppWindow.Resize(new((int)(400 * scale), (int)(720 * scale)));
        await WaitFor(() => row.MaxWidth < wide && FitsInClientArea(favorite) && FitsInClientArea(clear));
        // The smoke runner now closes the window with the picker still loaded.

        bool FitsInClientArea(FrameworkElement button) => button.Visibility == Visibility.Visible && button.ActualWidth > 0
            && button.TransformToVisual(Shell).TransformPoint(new(button.ActualWidth, 0)).X <= AppWindow.ClientSize.Width / scale;
    }

    internal async Task RunDecisionsSmokeAsync(bool agentsOnly, bool contextOnly, bool chatSettingsOnly, bool dictationOnly, bool clipboardOnly)
    {
        await WaitFor(() => _agentCatalogReady && _models.Count != 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        _appAgentChoices[AppAgentRole.ConversationName] = new(false);
        if (clipboardOnly) { await CheckComposerClipboardAsync(); return; }
        if (dictationOnly) { await CheckDictationAsync(); return; }
        _preferences.ShowMetrics = true;
        _preferences.ShowContextSize = true;
        if (contextOnly || chatSettingsOnly)
        {
            StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
            SelectRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
            if (chatSettingsOnly) { await CheckChatSettingsAsync(); await CheckChatConfigurationSaveAsync(); }
            else await CheckContextPreferencesAsync();
            return;
        }
        await CheckAgentDialogAsync();
        if (agentsOnly) return;
        await CheckRouteSettingsAsync();
        await CheckModelContextSettingsAsync();
        await CheckModelPickerAsync();
        await CheckComposerSkillsAsync();
        await CheckComposerPluginsAsync();
        await CheckContextPreferencesAsync();
        _preferences.LocalPlugins.Add("local-charts");
        RefreshChatControls();
        var toolBadge = _pluginBadges["local-charts"];
        Check(toolBadge.Visibility == Visibility.Visible && _composerMeta.Visibility == Visibility.Visible,
            "An enabled local plugin should be visible above the prompt.");
        _preferences.ToolChoice = ChatToolChoice.None;
        RefreshChatControls();
        Check(toolBadge.Visibility == Visibility.Collapsed, "Do not show plugins suppressed by tool choice.");
        _preferences.ToolChoice = ChatToolChoice.Automatic;
        RefreshChatControls();
        Invoke(toolBadge);
        await WaitFor(() => toolBadge.Visibility == Visibility.Collapsed);
        Check(!_preferences.LocalPlugins.Contains("local-charts") && _composerMeta.Visibility == Visibility.Collapsed,
            "Removing the last badge should disable the plugin and hide the empty row.");
        var settings = (StackPanel)BuildDecisionSettings([]);
        var execution = (ComboBox)settings.Children[0];
        var route = (ToggleSwitch)settings.Children[1];
        Check(settings.Children.Count == 2 && execution.SelectedIndex == 0 && !route.IsOn, "Unexpected defaults or extra Decisions controls.");
        execution.SelectedIndex = 1;
        Check(!route.IsEnabled, "Hosted mode must disable the route decision switch.");
        execution.SelectedIndex = 0;
        route.IsOn = true;
        await WaitFor(() => _preferences.RouteDecision);

        await PickAsync(_model, "Luna", [Edition.Luna, Edition.Terra]);
        Check(_modelCaption.Text == "Luna, Terra", "The model picker must summarize display names in selection order.");
        var toolbar = (Grid)_dock.Children[_dock.Children.IndexOf(_prompt) + 1];
        Check(_reasoning is { Visibility: Visibility.Visible, IsEnabled: true, IsTabStop: true, SelectedItem: "Default" }
            && AutomationProperties.GetName(_reasoning) == "Reasoning level"
            && _reasoning.Items.Cast<string>().SequenceEqual(new[] { "Default", "Low", "Medium", "High" })
            && _reasoning.Parent is StackPanel right && toolbar.Children.Contains(right) && right.HorizontalAlignment == HorizontalAlignment.Right,
            "The reasoning picker should be keyboard-accessible and on the right below the prompt.");
        _reasoning.SelectedItem = "Medium";
        await WaitFor(() => _state.ReadPreferences().Reasoning == ChatReasoningLevel.Medium);
        _prompt.Text = "Pick the answer model and route";
        await WaitFor(() => _send.IsEnabled);
        var turn = SendAsync();
        await WaitFor(() => _edition.Calls.Count == 1);
        Check(!_reasoning.IsEnabled, "A pending turn should disable the reasoning picker.");
        Check(_welcome.Visibility == Visibility.Visible && !_chatSpinner.IsActive && _chatProgressText.Text.Length == 0
            && _chatProgress.Visibility == Visibility.Collapsed, "Do not show first-turn preparation progress on Welcome.");
        Check(_chatProgress.HorizontalAlignment == HorizontalAlignment.Center
            && _dock.Children.IndexOf(_chatProgress) + 1 == _dock.Children.IndexOf(_composerMeta)
            && _dock.Children.IndexOf(_composerMeta) + 1 == _dock.Children.IndexOf(_attachmentStrip)
            && _dock.Children.IndexOf(_attachmentStrip) + 1 == _dock.Children.IndexOf(_prompt), "Progress, metadata and attachments should be above the prompt.");
        var gate = _edition.HoldFirstDecision!;
        _edition.HoldFirstDecision = null;
        var heldReply = _edition.HoldReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        await WaitFor(() => _edition.Calls.Count == 3 && _chatProgressText.Text == "Assistant is responding…");
        Check(_welcome.Visibility == Visibility.Collapsed && _chatProgress.Visibility == Visibility.Visible && _chatSpinner.IsActive,
            "Show progress once the first message has been placed in the conversation.");
        _edition.HoldReply = null;
        heldReply.SetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.Calls.SequenceEqual(new[] { Edition.Terra, "/v1/responses", "reply" }) && !_chatSpinner.IsActive
            && _preferences.GatewayProtocol == ChatProtocol.ApiChat && _modelCandidates.SequenceEqual(new[] { Edition.Luna, Edition.Terra }),
            "The model winner should route the reply, not change the candidate list or manual protocol.");
        Check(_reasoning.IsEnabled && _edition.LastReplyEffort == "medium", "The selected effort should follow the resolved Responses route.");
        CheckReply("Terra reply", ["Decision", "Route decision"]);
        var userCopy = ((Grid)_turns.Children[0]).Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single();
        var replyCopy = _replyViews.Last().Copy;
        Check(AutomationProperties.GetName(userCopy) == "Copy message" && userCopy.HorizontalAlignment == HorizontalAlignment.Right
            && userCopy.Width == replyCopy.Width && userCopy.Height == replyCopy.Height && userCopy.Style == replyCopy.Style,
            "User messages should have the same copy button as assistant replies, aligned to the right.");
        Check(_contextBar.Visibility == Visibility.Visible && _contextBar.Maximum == 6 && _contextBar.Value == 6
            && _contextMeter.Visibility == Visibility.Visible && AutomationProperties.GetHelpText(_contextBar).StartsWith("Tokens used: 7 of 6")
            && _conversationCost.Visibility == Visibility.Collapsed,
            "Use the routed reply model's window, clamp the progress bar, and hide a single price.");

        _agentMode = true;
        RefreshChatControls();
        await PickAsync(_agentPicker, "Fixture Alpha", ["remote:alpha", "remote:beta"]);
        _prompt.Text = "Pick the right agent";
        await WaitFor(() => _send.IsEnabled);
        await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.Calls.Skip(3).SequenceEqual(new[] { "remote:beta", Edition.Terra, "/v1/responses", "reply" }), "Agent/model/route decisions ran out of order.");
        CheckReply("Beta reply", ["Decision", "Decision", "Route decision"]);
        Check(_conversationCost.Visibility == Visibility.Visible, "Two zero-priced replies must reveal the conversation total.");
        _preferences.ShowContextSize = false;
        RefreshChatPresentation();
        Check(_contextMeter.Visibility == Visibility.Collapsed && _conversationCost.Visibility == Visibility.Visible,
            "Show context size should not toggle pricing.");
        _preferences.ShowDecisions = true;
        RefreshChatPresentation();
        Check(_replyViews.Last().Activities.Count > 0, "Show decisions did not reveal the recorded activity.");

        _edition.HoldFirstDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _prompt.Text = "Stop during agent choice";
        await WaitFor(() => _send.IsEnabled);
        var stoppedTurn = SendAsync();
        await WaitFor(() => _chatProgressText.Text == "Choosing an agent…" && _edition.Calls.Count == 8);
        _turn!.Cancel();
        await stoppedTurn.WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.Calls.Count == 8 && !_chatSpinner.IsActive && _chatProgress.Visibility == Visibility.Collapsed && _status == "Reply stopped.",
            "Stop must cancel the decision before dispatch and clear the progress row.");
        SelectRoute(ChatTarget.Agents, ChatProtocol.ApiChat);
        Check(_reasoning.Visibility == Visibility.Collapsed, "Hosted Agents should not display the reasoning picker.");
        await CheckContextDialogAsync(expectJson: false);
        await CheckImagesAsync();
        await CheckVideosAsync();
        await CheckChatAttachmentsAsync();
        await CheckToolApprovalAsync();
    }

    private async Task CheckDictationAsync()
    {
        var settings = (StackPanel)BuildChatPreferences();
        var selector = ((StackPanel)settings.Children[1]).Children.OfType<SettingsCard>().Select(card => card.Content).OfType<ComboBox>().Single();
        Check(_preferences.Dictate == DictationMode.Windows && selector.Items.Count == 3 && _chatDictate.IsEnabled, "Windows defaults to an enabled native dictation button.");
        selector.SelectedIndex = 1;
        await WaitFor(() => _state.ReadPreferences().Dictate == DictationMode.Transcriptions);
        var captures = new List<DictationCapture>();
        _createDictationMicrophone = () => { var capture = new DictationCapture(); captures.Add(capture); return capture; };
        foreach (var (page, promptKey) in new[] { ("chat", "AskAnything"), ("images", "ImagePrompt"), ("videos", "VideoPrompt"), ("speech", "SpeechText") })
        {
            ShowPage(page);
            await WaitFor(() => ComposerButton() is { IsEnabled: true });
            var mic = ComposerButton()!;
            var input = page == "chat" ? _prompt : VideoVisuals<TextBox>(PageHost).Single(box => AutomationProperties.GetName(box) == L.Text(promptKey));
            input.Text = "keep replace, suffix";
            input.Select(5, 7);
            var count = _edition.TranscriptionCalls.Count;
            Invoke(mic);
            await WaitFor(() => input.IsReadOnly && AutomationProperties.GetName(mic) == L.Text("StopDictation"));
            Check(_edition.TranscriptionCalls.Count == count, "Do not upload audio before stop.");
            Invoke(mic);
            await WaitFor(() => !input.IsReadOnly && input.Text == "keep dictated, suffix");
            Check(input.SelectionStart == 13 && input.SelectionLength == 0 && captures[^1].Released
                && _edition.TranscriptionCalls.Count == count + 1 && _edition.TranscriptionCalls[^1].EndsWith("/stream", StringComparison.Ordinal),
                "Each composer must commit the selected draft text, release the mic, and use the file stream endpoint.");
        }

        ShowPage("chat");
        Invoke(_chatDictate);
        await WaitFor(() => _prompt.IsReadOnly);
        ShowPage("images");
        await WaitFor(() => _composerDictation is null);
        Check(captures[^1].Released && _edition.TranscriptionCalls.Count == 4 && _prompt.Text == "keep dictated, suffix", "Navigating away discards audio without changing the draft.");
        selector.SelectedIndex = 2;
        await WaitFor(() => ComposerButton() is { Visibility: Visibility.Collapsed } && _state.ReadPreferences().Dictate == DictationMode.Off);

        _transcriptionSettings = new() { Model = Edition.LiveDictation, Route = TranscriptionRoute.ApiStream };
        ShowPage("transcriptions");
        await WaitFor(() => !_loadingTranscriptions && TranscriptionMic() is not null);
        Check(!TranscriptionMic()!.IsEnabled && CanStartRealtimeTranscription(TranscriptionChoice()), "Live models use the separate Real-time action, not the recording button.");
        var results = VideoVisuals<NavigationView>(PageHost).Single(view => AutomationProperties.GetName(view) == L.Text("Transcriptions"));
        var streaming = results.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, L.Text("TranscriptionStreaming")));
        Check(streaming.Visibility == Visibility.Visible && !streaming.IsEnabled && !ReferenceEquals(results.SelectedItem, streaming),
            "Streaming stays visible but disabled while idle, even when the selected model supports realtime.");
        _transcriptionSettings = _transcriptionSettings with { Model = Edition.RecordedDictation };
        _refreshTranscriptionPage?.Invoke();
        var record = TranscriptionMic()!;
        Check(record.IsEnabled, "The transcription page recording button is independent of the Off preference.");
        var fixtureDirectory = Directory.CreateTempSubdirectory("streaik-staged-audio-");
        try
        {
            var path = Path.Combine(fixtureDirectory.FullName, "staged.wav");
            await File.WriteAllBytesAsync(path, "RIFF"u8.ToArray());
            await StageTranscriptionFilesAsync(async () => new IStorageItem[] { await StorageFile.GetFileFromPathAsync(path) }, _transcriptionsPageVersion);
            Check(_transcriptionFiles.Count == 1, "Stage an independent file before recording.");
            Invoke(record);
            await WaitFor(() => _transcriptionDictationStop is not null);
            Invoke(record);
            await WaitFor(() => _transcriptionRun is null && _transcriptions.Any(entry => entry.Transcript.Text == "dictated"));
            Check(_edition.TranscriptionCalls.Count == 5 && _edition.TranscriptionCalls[^1] == "/gateway/api/transcriptions"
                && captures[^1].Released && _transcriptionFiles.Count == 1, "Upload only the recorded clip with the batch route; leave staged files alone.");
            await RunTranscriptionAsync(active =>
            {
                Check(active && streaming.IsEnabled, "Uploading on the stream route enables the Streaming tab.");
                results.SelectedItem = streaming;
            });
            Check(_edition.TranscriptionCalls.Count == 6 && _edition.TranscriptionCalls[^1] == "/gateway/api/transcriptions/stream"
                && _transcriptionFiles.Count == 0 && streaming.IsEnabled && ReferenceEquals(results.SelectedItem, streaming),
                "Manual uploads use the configured file route and keep the preview available.");
        }
        finally { fixtureDirectory.Delete(recursive: true); }

        Button? ComposerButton() => VideoVisuals<Button>(PageHost).SingleOrDefault(button => button.Name == "ComposerDictate");
        Button? TranscriptionMic() => VideoVisuals<Button>(PageHost).SingleOrDefault(button => button.Name == "TranscriptionDictate");
    }

    private sealed class DictationCapture : IPcmAudioSource, IPcmAudioCapture
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Released { get; private set; }
        public ValueTask<IPcmAudioCapture> StartAsync(int sampleRate, CancellationToken token) => ValueTask.FromResult<IPcmAudioCapture>(this);
        public void Stop() => _stopped.TrySetResult();
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken token)
        { yield return new byte[3200]; await _stopped.Task.WaitAsync(token); }
        public ValueTask DisposeAsync() { Released = true; return ValueTask.CompletedTask; }
    }

    private async Task CheckRouteSettingsAsync()
    {
        var refresh = new List<Action>();
        var settings = (StackPanel)BuildRouteSettings(refresh);
        refresh.ForEach(action => action());
        var gateway = (StackPanel)settings.Children[0];
        var agents = (StackPanel)settings.Children[1];
        Check(settings.Children.Count == 2 && gateway.Children[0] is ToggleSwitch { IsOn: true, IsEnabled: false }
            && gateway.Children[1] is TextBox { IsReadOnly: true, Text: "https://fixture.invalid/gateway/" },
            "Azure must lock Gateway on, display its read-only endpoint and omit Direct.");
        var agentsToggle = (ToggleSwitch)agents.Children[0];
        _agentMode = true;
        Check(RouteMenu()?.Items.OfType<MenuFlyoutSubItem>().Any(item => item.Text == "Agents") == true,
            "A configured and enabled Agents route is visible in Agent chat.");
        agentsToggle.IsOn = false;
        await WaitFor(() => !_connecting && _edition.Agents is null);
        Check(RouteMenu()?.Items.OfType<MenuFlyoutSubItem>().Any(item => item.Text == "Agents") == false,
            "Turning Agents off hides the execution route.");
        Check(_agentCatalogReady && _agents.Any(agent => agent.Id == "alpha"), "The central catalog must remain loaded with execution disabled.");
        var alpha = _agents.Single(agent => agent.Id == "alpha");
        StartCatalogChat(ChatTarget.Agents, alpha);
        await WaitFor(() => SelectedAgentDefinition is not null);
        Check(ActiveChatRoute?.Target == ChatTarget.Gateway && SelectedAgentDefinition!.Instructions == "Use alpha instructions.",
            "With execution disabled, open a central agent through Gateway and read its definition from the directory.");

        _edition.RunAgentsLocally = true;
        agentsToggle.IsOn = true;
        await WaitFor(() => !_connecting && _agentCatalogReady);
        _prompt.Text = "Run the Cloud agent locally";
        await WaitFor(() => _send.IsEnabled);
        await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var localRequest = _edition.LocalAgentRequests.Single();
        Check(!localRequest.TryGetProperty("model", out _) && localRequest.GetProperty("agent").GetProperty("instructions").ValueEquals("Use alpha instructions."),
            "A separate runtime must receive the fetched definition inline, not a catalog ID it cannot resolve.");

        _edition.AgentDetailsUnavailable = true;
        StartCatalogChat(ChatTarget.Agents, _agents.Single(agent => agent.Id == "beta"));
        _prompt.Text = "Cannot run without the definition";
        await WaitFor(() => _agentDetailsRequest is null);
        Check(!_send.IsEnabled && _agentChatHint.Text.Contains("no readable definition", StringComparison.Ordinal),
            "An unavailable Cloud definition must not fall back to sending a bare agent ID to Local.");
        _edition.AgentDetailsUnavailable = false;
        _edition.RunAgentsLocally = false;
        RestoreChatMode(new());
        ResetConversation();
        RefreshChatControls();
    }

    internal async Task RunComposerSkillsSmokeAsync()
    {
        await WaitFor(() => _models.Count != 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
        SelectRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
        await CheckComposerSkillsAsync();
    }

    private async Task CheckComposerSkillsAsync()
    {
        var localId = _state.ReadSkills(_edition.Profile).Single().Id;
        await WaitFor(() => _skillBadges.TryGetValue((null, Edition.ProviderSkill), out var badge) && badge.Caption.Text == "Provider fixture");
        var provider = _skillBadges[(null, Edition.ProviderSkill)].Button;
        var missing = _skillBadges[(null, Edition.MissingSkill)];
        var local = _skillBadges[(localId, null)].Button;
        Check(AutomationProperties.GetName(local) == "Remove local-fixture from chat context" && missing.Caption.Text == Edition.MissingSkill,
            "Show enabled local and provider skills and keep missing selections removable.");
        var gatewayScope = _edition.Gateway.SkillGatewayScope;
        Invoke(provider);
        await WaitFor(() => !_skillBadges.ContainsKey((null, Edition.ProviderSkill)));
        var saved = _state.ReadChatSkillPreferences(_edition.Profile, gatewayScope);
        Check(saved.Execution == SkillExecution.Hosted && saved.SelectedIds().SequenceEqual([Edition.MissingSkill]),
            "Removing one provider badge must preserve execution mode and other selections.");
        Invoke(missing.Button);
        await WaitFor(() => !_skillBadges.ContainsKey((null, Edition.MissingSkill)));
        Invoke(local);
        await WaitFor(() => _skillBadges.Count == 0);
        Check(!_state.ReadSkills(_edition.Profile).Single().Enabled
            && _state.ReadChatSkillPreferences(_edition.Profile, gatewayScope).SelectedIds().Length == 0
            && _composerMeta.Visibility == Visibility.Collapsed, "Badge removal must persist and collapse the empty badge row.");

        var (executionCard, _) = BuildChatSkillExecution(ActiveChatRoute)!.Value;
        var execution = ((StackPanel)((Border)executionCard).Child).Children.OfType<ComboBox>().Single();
        Check(Equals(execution.Header, "Execution") && execution.SelectedIndex == (int)SkillExecution.Hosted,
            "The relocated Execution selector must keep the saved setting.");
        execution.SelectedIndex = (int)SkillExecution.Default;

        var menu = (MenuFlyout)_attachmentMenu.Flyout;
        await OpenPickerAsync(menu, _attachmentMenu);
        Check(menu.Items[^3] is MenuFlyoutSubItem { Text: "Model Context" } context &&
            context.Items[0] is MenuFlyoutItem { Text: "Prompts", IsEnabled: false } &&
            context.Items[1] is MenuFlyoutItem { Text: "Resources", IsEnabled: false } && context.Items[2] is MenuFlyoutSeparator &&
            context.Items[^1] is MenuFlyoutItem { Text: "More…" } && menu.Items[^2] is MenuFlyoutItem { Text: "Skills" } &&
            menu.Items[^1].Visibility == Visibility.Collapsed, "Model Context shows both disabled actions above More; Skills still opens directly.");
        await ClosePickerAsync(menu);

        var opened = ShowChatSkillsPickerAsync();
        await WaitFor(() => _settingsDialog is { IsLoaded: true } dialog && VideoVisuals<ToggleSwitch>(dialog).Count() == 2);
        var picker = _settingsDialog!;
        var tabs = VideoVisuals<NavigationView>(picker).Single();
        Check(SelectedFilter(tabs) == "all", "The Skills picker should open on All.");
        var search = VideoVisuals<TextBox>(picker).Single();
        search.Text = "Local fixture skill";
        await WaitFor(() => VideoVisuals<ToggleSwitch>(picker).Count() == 1);
        Check(AutomationProperties.GetName(VideoVisuals<ToggleSwitch>(picker).Single()) == "local-fixture", "Search must match skill descriptions.");
        var favorite = VideoVisuals<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(picker)
            .Single(button => AutomationProperties.GetName(button).Contains("local-fixture", StringComparison.Ordinal));
        ((IToggleProvider)new ToggleButtonAutomationPeer(favorite).GetPattern(PatternInterface.Toggle)).Toggle();
        tabs.SelectedItem = tabs.MenuItems[1];
        search.Text = "";
        await WaitFor(() => VideoVisuals<ToggleSwitch>(picker).Count() == 1);
        Check(Favorites.Skills.Contains(CatalogFavorites.SkillKey(localId)), "Favoriting in the picker must persist to the library.");
        _settingsDialog!.Hide();
        await opened.WaitAsync(TimeSpan.FromSeconds(10));

        await OpenPickerAsync(menu, _attachmentMenu);
        var shortcuts = (MenuFlyoutSubItem)menu.Items[^2];
        Check(shortcuts.Text == "Skills" && shortcuts.Items.OfType<MenuFlyoutItem>().Select(item => item.Text).SequenceEqual(new[] { "local-fixture", "More…" }),
            "Favorites that can be enabled must appear above More.");
        await ClosePickerAsync(menu);

        opened = ShowChatSkillsPickerAsync();
        await WaitFor(() => _settingsDialog is { IsLoaded: true } dialog && VideoVisuals<ToggleSwitch>(dialog).Count() == 2);
        foreach (var toggle in VideoVisuals<ToggleSwitch>(_settingsDialog!).ToArray()) toggle.IsOn = true;
        await WaitFor(() => _skillBadges.Count == 2);
        Check(_skillBadges[(null, Edition.ProviderSkill)].Caption.Text == "Provider fixture"
            && _state.ReadChatSkillPreferences(_edition.Profile, gatewayScope).Execution == SkillExecution.Default,
            "The picker should update badges immediately without changing the execution preference.");
        _settingsDialog!.Hide();
        await opened.WaitAsync(TimeSpan.FromSeconds(10));
        await OpenPickerAsync(menu, _attachmentMenu);
        Check(menu.Items[^2] is MenuFlyoutItem { Text: "Skills" }, "An already-enabled favorite is not a quick action.");
        await ClosePickerAsync(menu);
        foreach (var badge in _skillBadges.Values.ToArray()) Invoke(badge.Button);
        await WaitFor(() => _skillBadges.Count == 0);
    }

    private async Task CheckComposerPluginsAsync()
    {
        var profile = _edition.Profile!;
        const string name = "plugin-smoke";
        var package = AgentPluginPackage.Load(new(Guid.NewGuid(), [AgentPluginPackage.WriteManifest(new(name)),
            new("skills/plugin-fixture/SKILL.md", Encoding.UTF8.GetBytes("---\nname: plugin-fixture\ndescription: Check the package.\n---\nRead the fixture."))], []));
        await PluginLibraryAsync(profile, items => [.. items, package], _lifetime.Token);
        _chatPluginPreview?.Request?.Cancel();
        _chatPluginPreview = null;
        RefreshComposerMetadata(ActiveChatRoute);
        await WaitFor(() => _chatPluginPreview is { Catalog: not null });
        var menu = (MenuFlyout)_attachmentMenu.Flyout;
        await OpenPickerAsync(menu, _attachmentMenu);
        var submenu = (MenuFlyoutSubItem)menu.Items[^1];
        Check(submenu is { Text: "Plugins", Visibility: Visibility.Visible, Icon: not null } && submenu.Items.Count == 1 &&
            submenu.Items[0] is MenuFlyoutItem { Text: name, Icon: null }, "The plugin icon belongs on the submenu, not its individual shortcut.");
        await ClosePickerAsync(menu);
        var id = ChatPluginCatalog.InstalledId(package);
        Check(SetInstalledChatPlugin(_chatPluginPreview!, package, true), "The composer must enable the installed package.");
        await WaitFor(() => _agentPluginBadges.ContainsKey((id, "plugin:plugin-smoke/plugin-fixture")));
        await OpenPickerAsync(menu, _attachmentMenu);
        Check(menu.Items[^1].Visibility == Visibility.Collapsed, "Enabling the last plugin hides the composer submenu.");
        await ClosePickerAsync(menu);

        var clientRequest = await SendPluginTurnAsync();
        Check(clientRequest.Contains("plugin:plugin-smoke/plugin-fixture", StringComparison.Ordinal) &&
            !clientRequest.Contains("application/zip", StringComparison.Ordinal), "Default client execution includes the plugin's skill without uploading the archive.");

        var (card, _) = BuildChatPluginExecution(ActiveChatRoute)!.Value;
        var fields = (StackPanel)((Border)card).Child;
        var execution = fields.Children.OfType<ComboBox>().Single();
        Check(fields.Children.OfType<TextBlock>().Single().Text == "Plugins" && execution.SelectedIndex == (int)ChatPluginExecution.Default,
            "The Hosted tool card has a Plugins title and uses Default execution.");
        execution.SelectedIndex = (int)ChatPluginExecution.Hosted;
        await WaitFor(() => !_agentPluginBadges.ContainsKey((id, "plugin:plugin-smoke/plugin-fixture")));
        Check(_state.ReadChatPluginPreferences(profile).IsEnabled(package.Data.Id), "Changing execution must not clear the selection.");
        var request = await SendPluginTurnAsync();
        Check(request.Contains("\"name\":\"plugins\"", StringComparison.Ordinal) && request.Contains("application/zip", StringComparison.Ordinal),
            "A regular Hosted chat sends the selected plugin archive to the gateway.");
        Invoke(_agentPluginBadges[(id, null)]);
        await WaitFor(() => !_agentPluginBadges.ContainsKey((id, null)));
        Check(!_state.ReadChatPluginPreferences(profile).IsEnabled(package.Data.Id), "Removing a plugin badge persists the deselection.");
        await OpenPickerAsync(menu, _attachmentMenu);
        Check(menu.Items[^1] is MenuFlyoutSubItem { Visibility: Visibility.Visible }, "Removing a plugin makes its shortcut available again.");
        await ClosePickerAsync(menu);

        async Task<string> SendPluginTurnAsync()
        {
            var before = _edition.ApprovalRequests.Count;
            _prompt.Text = "Composer plugin fixture";
            await WaitFor(() => _send.IsEnabled);
            await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(_edition.ApprovalRequests.Count == before + 1, "Expected one request for the fixture turn.");
            return _edition.ApprovalRequests.Last().GetRawText();
        }
    }

    private async Task CheckAgentDialogAsync()
    {
        var viewport = AppWindow.Size;
        var catalog = _models;
        var profile = _edition.Profile!;
        var bundled = _effectiveAppAgents.Defaults.First(entry => entry.Id == "chat");
        string[] order = ["General", "Details", "Realtime", "Model Context", "Skills", "Tools", "Configuration"];
        try
        {
            AppWindow.Resize(new(570, 620));
            await WaitFor(() => Shell.XamlRoot.Size.Width < 800);
            _models = [];
            ShowPage("agents");
            Button? add = null;
            await WaitFor(() => (add = VideoVisuals<Button>(Shell).FirstOrDefault(button => AutomationProperties.GetName(button) == "Add agent")) is not null);
            Invoke(add!);
            var create = await GetDialogAsync();
            var body = (Grid)create.Content;
            var tabs = Tabs(create);
            var labels = tabs.MenuItems.OfType<NavigationViewItem>().Select(item => item.Content).ToArray();
            Check(labels.SequenceEqual(order), $"Agent tabs should match the web order: {string.Join(", ", labels)}.");
            Check(body.Width < 750 && create.Title is "Create agent", $"The create dialog should fit a narrow viewport (body {body.Width}).");
            var primary = DialogButton(create, "PrimaryButton")!;
            Invoke(primary);
            await WaitFor(() => body.Children.OfType<InfoBar>().Single().IsOpen);
            var general = Panel(tabs, 0);
            EditField(general, "Name").Text = "Smoke agent";
            EditField(general, "Description").Text = "Created without a live catalog.";
            EditField(general, "Instructions").Text = "Use the fixture.";
            var sectionHost = body.Children.OfType<ContentControl>().Single(element => Grid.GetRow(element) == 2);
            foreach (var tab in tabs.MenuItems.OfType<NavigationViewItem>())
            {
                tabs.SelectedItem = tab;
                await WaitFor(() => ReferenceEquals(sectionHost.Content, tab.Tag));
            }
            var feedback = body.Children.OfType<InfoBar>().Single();
            feedback.IsOpen = false;
            Invoke(DialogButton(create, "PrimaryButton")!);
            await WaitFor(() => _settingsDialog is null || feedback.IsOpen);
            Check(_settingsDialog is null, $"The create dialog could not save: {feedback.Message}");
            var entry = _effectiveAppAgents.Defaults.Single(entry => entry.IsLocal && entry.Definition.Name == "Smoke agent");
            Check(_state.ReadAgentLibrary(profile).Local.ContainsKey(entry.Id) && ChatAgentOptions().Any(agent => agent.Id == entry.Key),
                "A local agent must persist and be available in the chat picker.");

            var editing = ShowAgentDialogAsync(entry, edit: true);
            var edit = await GetDialogAsync();
            EditField(Panel(Tabs(edit), 0), "Name").Text = "Unsaved name";
            edit.Hide();
            Check(!await editing && FindLocalAgent(entry.Key)?.Definition.Name == entry.Definition.Name,
                "Cancel must leave a saved agent untouched.");

            var renaming = ShowAgentDialogAsync(entry, edit: true);
            var rename = await GetDialogAsync();
            EditField(Panel(Tabs(rename), 0), "Name").Text = "Renamed agent";
            Invoke(DialogButton(rename, "PrimaryButton")!);
            Check(await renaming.WaitAsync(TimeSpan.FromSeconds(10)) && FindLocalAgent(entry.Key)?.Definition.Name == "Renamed agent",
                "Saving an edited agent should keep its local key.");

            var overriding = ShowAgentDialogAsync(bundled, edit: true);
            var overrideDialog = await GetDialogAsync();
            general = Panel(Tabs(overrideDialog), 0);
            Check(EditField(general, "Name").IsReadOnly, "A bundled agent's name is protected.");
            EditField(general, "Instructions").Text = "Override for this profile.";
            Invoke(DialogButton(overrideDialog, "PrimaryButton")!);
            Check(await overriding.WaitAsync(TimeSpan.FromSeconds(10)) && FindLocalAgent(bundled.Key) is { IsOverride: true, Definition.Instructions: "Override for this profile." }
                && _appAgentCatalog.Defaults.Single(item => item.Key == bundled.Key) == bundled,
                "Bundled edits must keep identity and not change the app defaults.");

            var hosted = ShowAgentDialogAsync(hosted: _agents.First(item => item.Id == "alpha"));
            await WaitFor(() => _settingsDialog is { IsLoaded: true });
            var hostedDialog = _settingsDialog!;
            Check(hostedDialog.PrimaryButtonText.Length == 0 && Tabs(hostedDialog).MenuItems.OfType<NavigationViewItem>()
                .Take(order.Length).Select(item => item.Content).SequenceEqual(order), "Hosted agents must use the same sections and remain read-only.");
            hostedDialog.Hide();
            await hosted;
        }
        finally
        {
            _settingsDialog?.Hide();
            _models = catalog;
            _state.ChangeAgentLibrary(profile, _ => AppAgentLibrary.Empty);
            var choices = _appAgentChoices;
            LoadAgentChoices();
            _appAgentChoices = choices;
            AppWindow.Resize(viewport);
            ShowPage("chat");
        }

        async Task<ContentDialog> GetDialogAsync()
        {
            await WaitFor(() => _settingsDialog is { IsLoaded: true } dialog && DialogButton(dialog, "PrimaryButton") is not null);
            return _settingsDialog!;
        }
        static NavigationView Tabs(ContentDialog dialog) => ((Grid)dialog.Content).Children.OfType<NavigationView>().Single();
        static StackPanel Panel(NavigationView tabs, int index) => (StackPanel)((ScrollViewer)((NavigationViewItem)tabs.MenuItems[index]).Tag).Content;
        static TextBox EditField(StackPanel panel, string label) => panel.Children.OfType<TextBox>().Single(box => Equals(box.Header, label));
    }

    private async Task CheckContextPreferencesAsync()
    {
        await CheckContextDialogAsync(expectJson: true);
        await CheckContextDialogAsync(expectJson: true, shareSystem: false);
        await CheckContextDialogAsync(expectJson: true, shareUser: false);
        await CheckContextDialogAsync(expectJson: true, shareSystem: false, shareUser: false);
    }

    private async Task CheckContextDialogAsync(bool expectJson, bool shareSystem = true, bool shareUser = true)
    {
        var original = (_preferences.ShareSystemContext, _preferences.ShareUserContext);
        (_preferences.ShareSystemContext, _preferences.ShareUserContext) = (shareSystem, shareUser);
        try
        {
            var opened = ShowContextAsync();
            try
            {
                await WaitFor(() => _settingsDialog is { IsLoaded: true });
                var dialog = _settingsDialog!;
                if (!shareSystem && !shareUser)
                    Check(dialog.Content is TextBlock text && text.Text == L.Text("NoAdditionalContext"),
                        "No metadata tabs should remain with both switches off.");
                else
                {
                    var body = (Grid)dialog.Content;
                    var tabs = body.Children.OfType<NavigationView>().Single();
                    var host = body.Children.OfType<ContentControl>().Single(control => Grid.GetRow(control) == 1);
                    var items = tabs.MenuItems.OfType<NavigationViewItem>().ToArray();
                    var enabled = new[] { shareSystem ? L.Text("System") : null, shareUser ? L.Text("User") : null }.OfType<string>();
                    Check(items.Select(tab => tab.Content).SequenceEqual(enabled), "The modal must list only enabled context tabs.");
                    foreach (var tab in items)
                    {
                        tabs.SelectedItem = tab;
                        await WaitFor(() => ReferenceEquals(host.Content, tab.Tag));
                        var content = ((ScrollViewer)host.Content).Content;
                        Check(expectJson ? content is JsonViewer : content is TextBlock text && text.Text.Contains("Hosted Agents"),
                            $"The {tab.Content} tab should show context directly, or explain why hosted routes omit it.");
                    }
                }
            }
            finally { _settingsDialog?.Hide(); }
            await opened.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { (_preferences.ShareSystemContext, _preferences.ShareUserContext) = original; }
    }

    private static Button[] DecisionButtons(ContentDialog dialog) => ((StackPanel)((Grid)dialog.Content).Children[1]).Children.OfType<Button>().ToArray();

    private async Task CheckChatDecisionDialogsAsync()
    {
        var tool = new ChatToolApproval("lookup", JsonSerializer.SerializeToElement(new { item = "A1" }));
        foreach (var approved in new[] { false, true })
        {
            var pending = ShowToolApprovalAsync(tool, CancellationToken.None);
            await WaitFor(() => _settingsDialog is { IsLoaded: true });
            var dialog = _settingsDialog!;
            var buttons = DecisionButtons(dialog);
            Check(Equals(dialog.Title, L.Text("Tool")) && dialog.DefaultButton == ContentDialogButton.None &&
                buttons.Select(button => button.Content).SequenceEqual(new[] { L.Text("Decline"), L.Text("Approve") }),
                "Execution approval should put Decline before Approve without a positive default action.");
            Invoke(buttons[approved ? 1 : 0]);
            Check(await pending.WaitAsync(TimeSpan.FromSeconds(10)) == approved, "The selected action must determine approval.");
        }

        var form = new ProviderInputForm("Enter your name.", (ProviderInputField[])
        [
            new("name", "string", "Name", null, true, null, JsonSerializer.SerializeToElement(new { type = "string", minLength = 1 })),
            new("confirmed", "boolean", "Confirmed", null, false, null, JsonSerializer.SerializeToElement(new { type = "boolean" }))
        ]);
        foreach (var (index, action) in new[] { (0, "cancel"), (1, "decline"), (2, "accept") })
        {
            var pending = ShowProviderInputAsync(form, CancellationToken.None);
            await WaitFor(() => _settingsDialog is { IsLoaded: true });
            var dialog = _settingsDialog!;
            var buttons = DecisionButtons(dialog);
            Check(dialog.DefaultButton == ContentDialogButton.None && !buttons[2].IsEnabled &&
                buttons.Select(button => button.Content).SequenceEqual(new[] { L.Text("Cancel"), L.Text("Decline"), L.Text("Accept") }),
                "Elicitation should put Accept last and disable it until the form is valid.");
            if (index == 2)
            {
                VideoVisuals<TextBox>((Grid)dialog.Content).Single(box => Equals(box.Header, "Name *")).Text = "Ada";
                await WaitFor(() => buttons[2].IsEnabled);
            }
            Invoke(buttons[index]);
            var answer = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(answer.Action == action && (index == 2 ? answer.Content?["name"].GetString() == "Ada" : answer.Content is null),
                "Elicitation must keep cancel, decline, and accept distinct.");
        }
    }

    private async Task CheckToolApprovalAsync()
    {
        _preferences.DecisionEndpoint = DecisionEndpoint.Off;
        foreach (var decision in new[] { "share", "decline", "stop" })
        {
            StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
            SelectRoute(ChatTarget.Gateway, ChatProtocol.ApiChat);
            _prompt.Text = "Look up inventory";
            await WaitFor(() => _send.IsEnabled);
            var before = _edition.ApprovalRequests.Count;
            var pending = SendAsync();
            await WaitFor(() => pending.IsCompleted || _settingsDialog is { IsLoaded: true });
            Check(!pending.IsCompleted, $"The approval turn ended without a dialog: {_status}");
            var review = _settingsDialog!;
            var previews = VideoVisuals<TextBox>((Grid)review.Content).ToArray();
            var buttons = DecisionButtons(review);
            Check(_edition.ApprovalRequests.Count == before + 1, "The decision was submitted before the user responded.");
            Check(_chatProgressText.Text == "Waiting for tool approval…", $"Unexpected pending approval progress: {_chatProgressText.Text}");
            Check(Equals(review.Title, "Review tool result") && review.DefaultButton == ContentDialogButton.None &&
                buttons.Select(button => button.Content).SequenceEqual(new[] { "Decline", "Share result" }),
                "Result review must preserve its wording and put the positive action last.");
            Check(previews is [{ IsReadOnly: true }, { IsReadOnly: true }] && previews[0].Text.Contains("A1") && previews[1].Text.Contains("stock"),
                $"Unexpected approval previews: {string.Join("; ", previews.Select(preview => $"{preview.Header}: {preview.Text}"))}");
            if (decision == "stop") _turn!.Cancel();
            else Invoke(buttons[decision == "share" ? 1 : 0]);
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Check(_settingsDialog is null && _edition.ApprovalRequests.Count == before + (decision == "stop" ? 1 : 2),
                "Stopping a modal must not send a continuation; a button decision must send it exactly once.");
            if (decision != "stop")
            {
                var followup = _edition.ApprovalRequests[^1].GetRawText();
                Check(followup.Contains("approval-from-gateway") && followup.Contains("stock") == (decision == "share"), "Only sharing can release the result.");
            }
        }
    }

    private async Task CheckChatAttachmentsAsync()
    {
        StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
        _preferences.DecisionEndpoint = DecisionEndpoint.Off;
        SelectRoute(ChatTarget.Gateway, ChatProtocol.ChatCompletions);
        Check(_attachmentMenu is { IsEnabled: true, Flyout: MenuFlyout menu }
            && menu.Items.OfType<MenuFlyoutItem>().Select(item => item.Text).SequenceEqual(new[] { "Add file…", "Add link…" })
            && _dock.AllowDrop && _attachmentStrip.Visibility == Visibility.Collapsed, "The attachment menu or drop target is missing.");

        var addLink = AddChatLinkAsync();
        await WaitFor(() => _settingsDialog is { IsLoaded: true } dialog && DialogButton(dialog, "PrimaryButton") is not null);
        var linkDialog = _settingsDialog!;
        var input = (TextBox)((StackPanel)linkDialog.Content).Children[0];
        input.Text = "file:///C:/temp/example.html";
        Invoke(DialogButton(linkDialog, "PrimaryButton")!);
        await WaitFor(() => ((StackPanel)linkDialog.Content).Children[1].Visibility == Visibility.Visible);
        input.Text = "https://example.com/reference";
        Invoke(DialogButton(linkDialog, "PrimaryButton")!);
        await addLink.WaitAsync(TimeSpan.FromSeconds(10));
        Check(_attachmentStrip.Visibility == Visibility.Visible && _send.IsEnabled && _prompt.Text.Length == 0, "A link alone must enable send.");
        Invoke((Button)_attachmentBadges.Children.Single());
        await WaitFor(() => _attachmentStrip.Visibility == Visibility.Collapsed);
        Check(!_send.IsEnabled, "Removing the only attachment should disable send.");

        var directory = Directory.CreateTempSubdirectory("streaik-chat-drop-");
        try
        {
            var path = Path.Combine(directory.FullName, "draft.html");
            await File.WriteAllTextAsync(path, "<p>Document from Windows</p>");
            var file = await StorageFile.GetFileFromPathAsync(path);
            await LoadChatFilesAsync<StorageFile>(() => Task.FromResult<IReadOnlyList<StorageFile>>(new[] { file }));
            Check(_send.IsEnabled && _attachmentBadges.Children.Count == 1, "A Windows StorageFile did not become a draft badge.");
            var calls = _edition.Calls.Count;
            await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(_conversation.Messages.Count == 0 && _send.IsEnabled && _attachmentBadges.Children.Count == 1
                && _edition.Calls.Count == calls && _status.Contains("does not support", StringComparison.Ordinal),
                "An incompatible file should leave the draft intact without dispatching a request.");

            await CheckChatSettingsAsync();

            var settings = ShowUserSettingsAsync();
            if (_settingsDialog is not { Content: NavigationView settingsTabs } userDialog)
                throw new InvalidOperationException("User settings must show its settings tabs.");
            var attachmentTab = settingsTabs.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "Attachments"));
            settingsTabs.SelectedItem = attachmentTab;
            var toggle = ((StackPanel)((ScrollViewer)attachmentTab.Tag).Content).Children.OfType<ToggleSwitch>().Single();
            Check(!toggle.IsOn && Equals(toggle.OffContent, "Convert files to text"), "Document conversion must be off by default.");
            toggle.IsOn = true;
            await WaitFor(() => _state.ReadPreferences().ConvertAttachmentsToText);
            userDialog.Hide();
            await settings.WaitAsync(TimeSpan.FromSeconds(10));
            SelectRoute(ChatTarget.Gateway, ChatProtocol.Responses);
            await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var user = _conversation.Messages[0];
            Check(_edition.Calls.Count == calls + 1 && _attachmentStrip.Visibility == Visibility.Collapsed
                && ChatAttachments.ConvertedName(user.Parts.Single()) == "draft.html" && PortableConversations.Text(user).Length == 0,
                "The attachment-only send did not convert the document, clear the draft, and dispatch a reply.");
            await LoadChatFilesAsync<StorageFile>(() => Task.FromResult<IReadOnlyList<StorageFile>>(new[] { file }));
            ResetConversation();
            Check(_attachmentStrip.Visibility == Visibility.Collapsed && !_send.IsEnabled, "A draft attachment leaked into a new conversation.");
        }
        finally { directory.Delete(recursive: true); }

    }

    private async Task CheckComposerClipboardAsync()
    {
        StartCatalogChat(ChatTarget.Gateway, _models.Single(item => item.Id == Edition.Terra));
        var directory = Directory.CreateTempSubdirectory("streaik-clipboard-");
        try
        {
            var documents = new List<IStorageItem>();
            foreach (var name in new[] { "notes.txt", "draft.md" })
            {
                var path = Path.Combine(directory.FullName, name);
                await File.WriteAllTextAsync(path, name);
                documents.Add(await StorageFile.GetFileFromPathAsync(path));
            }
            var files = new DataPackage();
            files.SetStorageItems(documents);
            var text = new DataPackage();
            text.SetText(@"C:\Documents\notes.txt");
            Check(!HasComposerClipboardFiles(text.GetView()), "Plain text must not be interpreted as a file attachment.");
            _prompt.Text = "Keep this prompt";
            await LoadChatAttachmentsAsync(() => ReadComposerClipboardFilesAsync(files.GetView()));
            Check(_attachmentBadges.Children.Count == 2 && _chatAttachments.Select(file => file.Name).SequenceEqual(documents.Select(file => file.Name)),
                "Pasted documents lost their filenames or did not become draft attachments.");

            using var png = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, png);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 1, 1, 96, 96, [10, 20, 30, 255]);
            await encoder.FlushAsync();
            png.Seek(0);
            var image = new DataPackage();
            image.SetBitmap(RandomAccessStreamReference.CreateFromStream(png));
            await LoadChatAttachmentsAsync(() => ReadComposerClipboardFilesAsync(image.GetView()));
            Check(_attachmentBadges.Children.Count == 3 && _chatAttachments[^1] is ChatFileAttachment { Name: "clipboard-image.png", MediaType: "image/png" }
                && _prompt.Text == "Keep this prompt" && _edition.Calls.Count == 0, "Pasting images must add a draft PNG without changing text or sending.");

            ShowPage("images");
            SelectImageRoute(ImageRoute.Edits);
            await LoadImageFilesAsync(() => ReadComposerClipboardFilesAsync(image.GetView()));
            await LoadImageFilesAsync(() => ReadComposerClipboardFilesAsync(files.GetView()));
            Check(_imageReferences is [ImageFile { Name: "clipboard-image.png" }] && _imageError == "Choose an image file."
                && _edition.ImageCalls.Count == 0, "Images must accept a bitmap and reject documents without sending.");

            ShowPage("videos");
            await LoadVideoFilesAsync(() => ReadComposerClipboardFilesAsync(image.GetView()));
            await LoadVideoFilesAsync(() => ReadComposerClipboardFilesAsync(files.GetView()));
            Check(_videoReferences is [VideoFile { Name: "clipboard-image.png" }] && _videoError == "Choose a supported image, video, or audio file."
                && _edition.VideoCalls.Count == 0, "Videos must accept a bitmap and reject documents without sending.");
        }
        finally { directory.Delete(recursive: true); }
    }

    internal async Task CheckModelContextSettingsAsync()
    {
        await WaitFor(() => CanShowSettings && CanChangeConnection && _edition.Profile is not null);
        var previousLanguage = _preferences.Language;
        var previousOptions = ChatMcpOptions;
        L.Use(UiLanguage.English);
        var settings = ShowUserSettingsAsync();
        try
        {
            var dialog = _settingsDialog!;
            var sections = (NavigationView)dialog.Content;
            var items = sections.MenuItems.OfType<NavigationViewItem>().ToArray();
            var index = Array.FindIndex(items, item => Equals(item.Content, "Model Context"));
            Check(index > 0 && index < items.Length - 1 && Equals(items[index - 1].Content, "Routes") && Equals(items[index + 1].Content, "Chat"),
                "Model Context must sit between Routes and Chat.");
            sections.SelectedItem = items[index];
            await CheckSidebarLabelFitsAsync(items[index], "Model Context");
            var body = (Grid)items[index].Tag;
            var tabs = (NavigationView)body.Children[0];
            var pages = tabs.MenuItems.OfType<NavigationViewItem>().ToArray();
            Check(tabs.PaneDisplayMode == NavigationViewPaneDisplayMode.Top && AutomationProperties.GetName(tabs) == "Model Context" &&
                pages.Select(item => item.Content).SequenceEqual(new[] { "Client", "Extensions" }) && Equals(tabs.SelectedItem, pages[0]),
                "Client and Extensions must be accessible top sections, with Client selected first.");
            await WaitFor(() => VideoVisuals<Slider>(body).Any());
            var slider = VideoVisuals<Slider>(body).Single();
            var switches = VideoVisuals<ToggleSwitch>(body).ToDictionary(toggle => AutomationProperties.GetName(toggle));
            Check(slider is { Minimum: 1, Maximum: 60, Value: 5, IsEnabled: true } && AutomationProperties.GetName(slider) == "Tool timeout" &&
                switches["Form"].IsOn && switches["Reset timeout on progress"].IsOn && switches["URL"] is { IsOn: false, IsEnabled: false } &&
                AutomationProperties.GetHelpText(switches["URL"]).Length > 0, "Client settings must expose the web defaults and explain why URL is disabled.");
            slider.Value = 60;
            switches["Form"].IsOn = false;
            switches["Reset timeout on progress"].IsOn = false;
            await WaitFor(() => _state.ReadChatMcpSettings(_edition.Profile!) is
                { FormElicitation: false, ToolTimeoutMinutes: 60, ResetTimeoutOnProgress: false });
            tabs.SelectedItem = pages[1];
            await WaitFor(() => VideoVisuals<ToggleSwitch>(body).Any(toggle => AutomationProperties.GetName(toggle) == "Apps"));
            var extensions = VideoVisuals<ToggleSwitch>(body).ToArray();
            Check(extensions.Select(toggle => AutomationProperties.GetName(toggle)).SequenceEqual(new[] { "Apps", "Skills" }) &&
                extensions.All(toggle => !toggle.IsOn && !toggle.IsEnabled), "Extensions must show disabled Apps and Skills switches.");
            L.Use(UiLanguage.Dutch);
            _refreshSettingsConnectionActions?.Invoke();
            Check(Equals(pages[1].Content, "Extensies") && Equals(slider.Header, "Tool timeout (60 minuten)"),
                "Model Context controls should follow language changes while the dialog is open.");
            Check(L.Text("Provider") == "Provider" && L.Text("ProviderName", "OpenAI") == "Provider: OpenAI",
                "Execution needs a plain Provider label; the API-key picker still needs the provider name.");
            await CheckSidebarLabelFitsAsync(items[index], "Model Context");
            L.Use(UiLanguage.Spanish);
            await CheckSidebarLabelFitsAsync(items[index], "Contexto del modelo");
        }
        finally
        {
            _settingsDialog?.Hide();
            await settings.WaitAsync(TimeSpan.FromSeconds(10));
            L.Use(previousLanguage);
            SaveChatMcpOptions(previousOptions);
        }

        static async Task CheckSidebarLabelFitsAsync(NavigationViewItem item, string text)
        {
            TextBlock? label = null;
            await WaitFor(() => (label = VideoVisuals<TextBlock>(item).FirstOrDefault(block => block.Text == text && block.ActualWidth > 0)) is not null);
            var available = label!.ActualWidth;
            label.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            Check(available + 1 >= label.DesiredSize.Width, $"The expanded Settings sidebar must not clip '{text}'.");
        }
    }

    private async Task CheckChatSettingsAsync()
    {
        var chatSettings = ShowChatSettingsAsync();
        if (_settingsDialog is not { Content: Grid chatBody } chatDialog || chatBody.Children[0] is not NavigationView chatTabs)
            throw new InvalidOperationException("Chat settings must show its settings tabs.");
        Check(Equals(chatDialog.Title, L.Text("Settings")), "The chat dialog must use the Settings title.");
        Check(chatTabs.MenuItems[0] is NavigationViewItem general && Equals(general.Content, L.Text("General")) &&
            Equals(chatTabs.SelectedItem, general), "Chat settings must open on General.");
        var chatContent = (ContentControl)chatBody.Children[1];
        await WaitFor(() => VideoVisuals<ComboBox>(chatContent).Count() >= 2);
        var structure = VideoVisuals<ComboBox>(chatContent).Single(picker => Equals(picker.Header, L.Text("ChatStructure")));
        var effort = VideoVisuals<ComboBox>(chatContent).Single(picker => Equals(picker.Header, L.Text("ChatEffort")));
        Check(structure.Items.Count == 1 && structure.SelectedItem is ComboBoxItem { Content: var value } && Equals(value, L.Text("Default")) &&
            !VideoVisuals<Slider>(chatContent).Any(), "General must show only Default structure and no delay.");
        var previous = effort.SelectedIndex;
        effort.SelectedIndex = (int)ChatReasoningLevel.High;
        Check(_preferences.Reasoning == ChatReasoningLevel.High && _reasoning.SelectedIndex == effort.SelectedIndex,
            "Changing Effort in General must also update the composer.");
        effort.SelectedIndex = previous;
        Check(!chatTabs.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, L.Text("Attachments"))),
            "Attachment conversion should not be in Chat settings.");
        Check(!chatTabs.MenuItems.OfType<NavigationViewItem>().Any(item => (item.Content as string)?.StartsWith(L.Text("Skills"), StringComparison.Ordinal) == true),
            "Skills should not be a standalone Chat settings tab.");
        Check(!chatTabs.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, L.Text("Plugins"))),
            "Plugins should not be a standalone Chat settings tab.");
        var toolsTab = chatTabs.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, L.Text("Tools")));
        if (toolsTab.Tag is not NavigationView { Content: ContentControl toolContent } toolTabs)
            throw new InvalidOperationException("Tools must have its own section navigation.");
        chatTabs.SelectedItem = toolsTab;
        await WaitFor(() => toolTabs.IsLoaded);
        var toolSections = toolTabs.MenuItems.OfType<NavigationViewItem>().ToArray();
        Check(toolTabs.PaneDisplayMode == NavigationViewPaneDisplayMode.Left
            && toolSections.Select(item => item.Content as string).SequenceEqual(new[] { L.Text("Hosted"), L.Text("Local"), L.Text("Choice") })
            && Equals(toolTabs.SelectedItem, toolSections[0]) && toolContent.Content == toolSections[0].Tag,
            "Tools must show Hosted, Local, and Choice in a vertical list, with Hosted selected.");
        if (!_agentMode && ActiveChatRoute?.Target is ChatTarget.Gateway or ChatTarget.Direct)
        {
            var hosted = (ScrollViewer)toolContent.Content;
            await WaitFor(() => VideoVisuals<ToggleSwitch>(hosted).Count() >= 6);
            Check(VideoVisuals<ToggleSwitch>(hosted).Select(AutomationProperties.GetName).SequenceEqual(new[]
                { L.Text("DateTimeTool"), L.Text("Wait"), L.Text("ToolSearch"), L.Text("ReadResources"), L.Text("ResourceSearch"), L.Text("SkillDiscovery") }),
                "Hosted must preserve the configurable tools on model chat routes.");
            var skillFields = ((StackPanel)hosted.Content).Children.OfType<Border>().Select(card => card.Child).OfType<StackPanel>()
                .Single(fields => fields.Children.OfType<TextBlock>().Any(label => label.Text == L.Text("Skills")));
            Check(skillFields.Children.OfType<ComboBox>().Single() is { SelectedIndex: (int)SkillExecution.Hosted } skillExecution
                && Equals(skillExecution.Header, L.Text("Execution")) && !skillFields.Children.OfType<ToggleSwitch>().Any(),
                "The Skills card in Tools → Hosted must contain only the saved Execution selector.");
            if (ActiveChatRoute?.Target == ChatTarget.Gateway)
            {
                var pluginFields = ((StackPanel)hosted.Content).Children.OfType<Border>().Select(card => card.Child).OfType<StackPanel>()
                    .Single(fields => fields.Children.OfType<TextBlock>().Any(label => label.Text == L.Text("Plugins")));
                Check(pluginFields.Children.OfType<ComboBox>().Single() is { SelectedIndex: (int)ChatPluginExecution.Default },
                    "Tools → Hosted keeps standalone plugin execution at Default.");
            }
        }
        toolTabs.SelectedItem = toolSections[1];
        await WaitFor(() => toolContent.Content == toolSections[1].Tag);
        Check(toolContent.Content is ScrollViewer { Content: Grid localTools }
            && localTools.Children.OfType<ToggleSwitch>().Count() == LocalPlugins.All.Count(),
            "Local must have one switch per local plugin.");
        chatDialog.Hide();
        await chatSettings.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private async Task CheckChatConfigurationSaveAsync()
    {
        var skills = ComposerSkillsFor(ActiveChatRoute) ?? throw new InvalidOperationException("Chat skills required.");
        _state.SaveChatSkillPreferences(skills.Profile, skills.Gateway.SkillGatewayScope, new());
        skills.Providers = [];
        var local = _state.ChangeSkills(skills.Profile, items => LocalSkills.SaveVersion(items,
            new("review-fixture", "Review a summary.", "Check the summary.", "", "", "", [])));
        var disabled = local.Select(skill => skill with { Enabled = false }).ToArray();
        skills.SetLocal(disabled);
        var dialogTask = ShowChatSettingsAsync();
        if (_settingsDialog is not { Content: Grid body } dialog || body.Children[1] is not ContentControl { Content: ScrollViewer { Content: StackPanel general } })
            throw new InvalidOperationException("Chat settings General tab required.");
        var card = general.Children.OfType<Border>().Single(element => element.Name == "ChatConfigurationSave");
        Check(card.Visibility == Visibility.Collapsed, "Save must be absent without selected context.");
        var first = _state.ChangeSkills(skills.Profile, _ => [disabled[0] with { Enabled = true }, disabled[1]]);
        UpdateComposerLocalSkills(skills.Profile, first);
        await WaitFor(() => VideoVisuals<ComboBox>(card).Any());
        var kind = VideoVisuals<ComboBox>(card).Single();
        Check(card.Visibility == Visibility.Visible && kind.Items.Count == 1 && kind.SelectedItem is ComboBoxItem { Content: var text } &&
              Equals(text, L.Text("Agent")), "One standalone item can be saved only as an Agent.");
        var name = VideoVisuals<TextBox>(card).Single();
        var save = VideoVisuals<Button>(card).Single(button => Equals(button.Content, L.Text("Save")));
        await WaitFor(() => name.IsLoaded && name.IsEnabled);
        name.Text = "Fixture Chat Agent";
        await WaitFor(() => save.IsEnabled);
        Invoke(save);
        await WaitFor(() => name.Text.Length == 0);
        var definition = _state.ReadAgentLibrary(skills.Profile).Local.Values.Single(item => item.Name == "Fixture Chat Agent");
        Check(definition.ConfiguredModels.Any() && ChatConfigurationSave.Tools(definition, "skills").Single().GetProperty("skills").GetArrayLength() == 1,
            "Saving an Agent must persist the current models and skill bundle.");
        name.Text = " fixture chat agent ";
        await WaitFor(() => save.IsEnabled);
        Invoke(save);
        await WaitFor(() => VideoVisuals<TextBlock>(card).Any(label => label.Text == L.Text("ChatSaveDuplicateAgent")));
        var both = _state.ChangeSkills(skills.Profile, items => items.Select(skill => skill with { Enabled = true }).ToArray());
        UpdateComposerLocalSkills(skills.Profile, both);
        Check(kind.Items.Count == 2, "Two standalone skills enable Save as Plugin.");
        kind.SelectedIndex = 0;
        name.Text = "fixture-chat-plugin";
        await WaitFor(() => save.IsEnabled);
        Invoke(save);
        await WaitFor(() => name.Text.Length == 0);
        Check(_state.ReadAgentPlugins(skills.Profile).Single(item => item.Manifest.Name == "fixture-chat-plugin").Skills.Count == 2,
            "Saving a Plugin must persist both skill bundles in the local plugin library.");
        dialog.Hide();
        await dialogTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Button? DialogButton(DependencyObject root, string name)
    {
        if (root is Button button && button.Name == name) return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (DialogButton(VisualTreeHelper.GetChild(root, i), name) is { } match) return match;
        return null;
    }

    private async Task CheckImagesAsync()
    {
        ShowPage("images");
        await WaitFor(() => _imageLibrary is not null && !_loadingImageLibrary);
        var pickerBar = (StackPanel)((Grid)PageHost.Children[0]).Children[0];
        var button = (DropDownButton)pickerBar.Children[0];
        var label = (TextBlock)button.Content;
        var flyout = (Flyout)button.Flyout;
        var flyoutPanel = (StackPanel)flyout.Content;
        var list = (ListView)flyoutPanel.Children[1];
        Check(label.Text == "Sunburst Image", "Use the app-assigned image model and its display name by default.");
        Invoke((Button)pickerBar.Children[1]);
        await WaitFor(() => label.Text == "Select image model");
        await PickAsync(button, "imagen-fixture", [Edition.ImageOther, Edition.ImageWinner]);
        Check(label.Text == "imagen-fixture, Sunburst Image" && list.ItemsSource is ICollectionView,
            "Image picker should group models and preserve the display labels and candidate order across searches.");

        var settings = ShowImageSettingsAsync();
        if (_settingsDialog?.Content is not Grid settingsBody || settingsBody.Children[0] is not ContentControl { Content: Grid sections }
            || sections.Children[0] is not NavigationView tabs || !tabs.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, "OpenAI")))
            throw new InvalidOperationException("Image settings must include the provider tab for the second selected model.");
        _settingsDialog.Hide();
        await settings.WaitAsync(TimeSpan.FromSeconds(10));

        _imagePrompt = "Image fixture";
        var cancelled = GenerateImagesAsync();
        await WaitFor(() => _edition.ImageCalls.Count == 1);
        Check(_imageStatus == "Choosing a model…" && _pendingImageCount == 0 && !button.IsEnabled,
            "Image model selection should be busy and cancellable without pending gallery tiles.");
        _imageRun!.Cancel();
        await cancelled.WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.ImageCalls.SequenceEqual(new[] { "decision" }) && _imageStatus == "Image generation stopped." && _imagePrompt == "Image fixture",
            "Stopping a decision should preserve the image draft and not send generation.");
        _edition.HoldFirstDecision = null;
        await GenerateImagesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.ImageCalls.SequenceEqual(new[] { "decision", "decision", Edition.ImageWinner })
            && _imageGallery.Count == 1 && _imageGallery[0].Saved is not null && label.Text == "imagen-fixture, Sunburst Image",
            "Dispatch only the winner and save it without changing the model picker.");

        _imagePrompt = "Edit fixture";
        _imageReferences.Add(new ImageLink(new("https://fixture.invalid/reference.png")));
        await GenerateImagesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.ImageCalls.Skip(3).SequenceEqual(new[] { Edition.ImageWinner }) && _imageGallery.Count == 2,
            "Skip Decisions when editing leaves a single eligible candidate.");

        _preferences.DecisionEndpoint = DecisionEndpoint.Off;
        _refreshImagePage?.Invoke();
        await OpenPickerAsync(flyout, button);
        Check(!list.IsMultiSelectCheckBoxEnabled && label.Text == "imagen-fixture", "Decisions Off must return to single selection.");
        Invoke(flyoutPanel.Children.OfType<Button>().Single(item => Equals(item.Content, "Use app default")));
        await WaitFor(() => label.Text == "Sunburst Image" && !flyout.IsOpen);
    }

    private async Task CheckVideosAsync()
    {
        _preferences.DecisionEndpoint = DecisionEndpoint.V1;
        ShowPage("videos");
        await WaitFor(() => _videoSession is not null && !_loadingVideos);
        var pickerBar = (StackPanel)((Grid)PageHost.Children[0]).Children[0];
        var picker = (DropDownButton)pickerBar.Children[0];
        Check(RouteMenu() is null, "Videos should not display a route menu.");
        Invoke((Button)pickerBar.Children[1]);
        await WaitFor(() => VideoModelChoices().Length == 0);
        await PickAsync(picker, "Other Video", [Edition.VideoOther, Edition.VideoWinner]);
        Check(VideoModelChoices().Select(model => model.Id).SequenceEqual(new[] { Edition.VideoOther, Edition.VideoWinner }), "Video picker keeps ordered decision candidates.");

        var settings = ShowVideoSettingsAsync();
        if (_settingsDialog?.Content is not Grid body || body.Children[0] is not ContentControl { Content: Grid sections }
            || sections.Children[0] is not NavigationView tabs
            || !tabs.MenuItems.OfType<NavigationViewItem>().Select(item => item.Content).SequenceEqual(new[] { "General", "Frames" }))
            throw new InvalidOperationException("Video settings must use the native General and Frames tabs.");
        _settingsDialog.Hide();
        await settings.WaitAsync(TimeSpan.FromSeconds(10));

        _videoPrompt = "Video fixture";
        _videoSettings = new() { Count = 2, MaxVideosPerCall = 1 };
        _edition.HoldFirstDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var submission = SubmitVideoAsync();
        await WaitFor(() => _edition.VideoCalls.Count == 1);
        Check(_videoGallery.Single().PendingMessage == ChoosingModel && !picker.IsEnabled, "Submission inserts a pending shimmer before model selection resolves.");
        _edition.HoldFirstDecision.SetResult();
        await submission.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitFor(() => _edition.VideoCalls.Contains("poll"));
        Check(_edition.VideoCalls.Count(call => call == "decision") == 1 && _edition.VideoCalls.Count(call => call == Edition.VideoWinner) == 2
            && _videoGallery.Single().Job.Operation == "google/Fixture_1" && _videoPrompt == "Video fixture"
            && _videoError?.Contains("Started 1 of 2 video jobs", StringComparison.Ordinal) == true,
            "One winner is reused across batches; partial failure must retain the accepted job and draft.");
        _edition.HoldFirstDecision = null;

        ShowPage("chat");
        _edition.FinishVideo.SetResult();
        await WaitFor(() => _videoGallery.Single().Job.Videos is { Count: 1 });
        Check(_page == "chat" && (await _videoSession!.Library.ListAsync(_lifetime.Token)).Single().Videos is { Count: 1 },
            "Video polling and persistence must finish off page.");
        ShowPage("videos");
        await WaitFor(() => VideoVisuals<MediaPlayerElement>(PageHost).Any());
        var player = VideoVisuals<MediaPlayerElement>(PageHost).Single();
        Check(!player.AutoPlay && player.AreTransportControlsEnabled && player.MediaPlayer is null,
            "Completed video exposes native playback and does not start until requested.");
        ShowPage("chat");
        await WaitFor(() => !player.IsLoaded && player.MediaPlayer is null);
    }

    private static IEnumerable<T> VideoVisuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in VideoVisuals<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private async Task CheckModelPickerAsync()
    {
        _prompt.Text = "Draft";
        await WaitFor(() => _modelCaption.Text != "Select model" && _send.IsEnabled);
        var flyout = (Flyout)_model.Flyout;
        var content = (StackPanel)flyout.Content;
        var search = (TextBox)content.Children[0];
        var list = (ListView)content.Children[1];
        await OpenPickerAsync(flyout, _model);
        await WaitFor(() => list.Items.Count == 3);
        Check(list.ItemsSource is ICollectionView { CollectionGroups.Count: 2 } && list.GroupStyle.Count == 1,
            "The native list did not group the model catalog by provider.");
        search.Text = "Fireworks AI";
        await WaitFor(() => list.Items.Count == 1);
        Check(list.Items[0] is CatalogItem { Id: "fireworks/accounts/team/model", Name: "accounts/team/model" },
            "Provider display name search or nested fallback label failed.");
        list.SelectedItems.Add(list.Items[0]);
        await ClosePickerAsync(flyout);
        Check(_modelCaption.Text == "accounts/team/model", "The closed picker used the full ID instead of the fallback label.");

        ((IInvokeProvider)new ButtonAutomationPeer(_clearModel).GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitFor(() => _modelCaption.Text == "Select model");
        Check(_modelCandidates is { Length: 0 } && !_send.IsEnabled && _model.IsEnabled && _prompt.Text == "Draft",
            "Clearing models must preserve the draft and disable sending until a model is picked.");
        await OpenPickerAsync(flyout, _model);
        await WaitFor(() => list.Items.Count == 3 && list.SelectedItems.Count == 0);
        list.SelectedItems.Add(list.Items.OfType<CatalogItem>().Single(item => item.Id == Edition.Luna));
        await ClosePickerAsync(flyout);
        await WaitFor(() => _modelCaption.Text == "Luna" && _send.IsEnabled);
        ResetConversation();
        _prompt.Text = "New draft";
        await WaitFor(() => _modelCaption.Text != "Select model" && _send.IsEnabled && _modelCandidates is null or { Length: 0 });
        _prompt.Text = "";
    }

    private async Task PickAsync(Button button, string firstSearch, string[] ids)
    {
        var flyout = (Flyout)button.Flyout;
        var content = (StackPanel)flyout.Content;
        var search = (TextBox)content.Children[0];
        var list = (ListView)content.Children[1];
        await OpenPickerAsync(flyout, button);
        await WaitFor(() => list.IsMultiSelectCheckBoxEnabled && list.Items.Count >= 2);
        var entries = list.Items.OfType<CatalogItem>().ToArray();
        list.SelectedItems.Add(entries.Single(item => item.Id == ids[0]));
        search.Text = entries.Single(item => item.Id == ids[1]).Name;
        await WaitFor(() => list.Items.Count == 1 && list.SelectedItems.Count == 0);
        list.SelectedItems.Add(list.Items[0]);
        search.Text = firstSearch;
        await WaitFor(() => list.Items.Count == 1 && list.SelectedItems.Count == 1);
        await ClosePickerAsync(flyout);
    }

    private static async Task OpenPickerAsync(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout, Button button)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object? sender, object args) => opened.TrySetResult();
        flyout.Opened += OnOpened;
        try
        {
            flyout.ShowAt(button);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { flyout.Opened -= OnOpened; }
    }

    private static async Task ClosePickerAsync(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        flyout.Closed += OnClosed;
        try
        {
            flyout.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { flyout.Closed -= OnClosed; }
    }

    private void CheckReply(string text, string[] titles)
    {
        var reply = _conversation.Messages[^1];
        Check(PortableConversations.Text(reply) == text && ChatTranscript.Group(reply, true, true).OfType<ReplyActivity>().Single().Pages
            .Select(page => page.Title).SequenceEqual(titles) && ChatTranscript.Group(reply, false, true).OfType<ReplyActivity>().Count() == 0,
            "Reply decision activity or visibility did not match the turn.");
        var view = _replyViews.Last();
        var badge = view.Header.Children.OfType<Border>().SingleOrDefault(child => child.Name == "AiGeneratedBadge");
        Check(badge is { Child: TextBlock { Text: "Generated by AI" } } && Grid.GetColumn(badge) + 1 == Grid.GetColumn(view.Timestamp)
            && view.Badges.Children.Count == 4 && view.Usage is { Cost: 0, TimeToFirstToken: 0.25, TokensPerSecond: 8 },
            "The AI disclosure or the native usage badges were missing from the reply.");
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for the WinUI fixture.");
            await Task.Delay(20);
        }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
