using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public partial class App : Application
{
    internal const string DisplayName = "Streaik Decisions Smoke", ExecutableName = "Streaik.Windows";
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
            await window.RunDecisionsSmokeAsync();
            window.Close();
            File.WriteAllText(result, "Multi-pickers, Decisions settings, live progress, model/agent/route ordering, and transcript activity passed.");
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
    private readonly HttpClient _http;
    internal readonly List<string> Calls = [];
    internal TaskCompletionSource? HoldFirstDecision { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Profile => "fixture";
    public string AccountLabel => "Fixture";
    public RequestUserIdentity? UserIdentity => null;
    public StreaikApi Gateway { get; }
    public StreaikApi Agents { get; }

    public Edition(string directory, Preferences preferences)
    {
        _http = new(new FixtureHandler(this));
        Gateway = new(_http, new Uri("https://fixture.invalid/gateway/"), (_, _, _) => ValueTask.CompletedTask);
        Agents = new(_http, new Uri("https://fixture.invalid/agents/"), (_, _, _) => ValueTask.CompletedTask);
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
                {"data":[{"id":"openai/gpt-6-luna","name":"Luna","type":"language"},{"id":"openai/gpt-6.1-terra","name":"Terra","type":"language"},
                {"id":"openai/gpt-6-luna","name":"Decision model","type":"decision"}]}
                """);
            if (path == "/agents/v1/models") return Response("""
                {"data":[{"id":"alpha","name":"Fixture Alpha"},{"id":"beta","name":"Fixture Beta"}]}
                """);
            if (path is "/agents/v1/models/alpha" or "/agents/v1/models/beta")
            {
                var id = path.Split('/')[^1];
                return Response(JsonSerializer.Serialize(new { id, agent = new
                {
                    name = id, description = "Fixture agent", instructions = $"Use {id} instructions.",
                    models = new[] { new { id = Luna, type = "decision" }, new { id = Luna, type = "language" }, new { id = Terra, type = "language" } }
                } }));
            }
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            if (path == "/gateway/v1/decisions")
            {
                var question = body.GetProperty("questions")[0];
                var choices = question.GetProperty("choices").EnumerateArray().Select(choice => choice.GetProperty("value").GetString()).ToArray();
                var winner = choices.Contains("remote:beta") ? "remote:beta" : choices.Contains("/v1/responses") ? "/v1/responses" : Terra;
                fixture.Calls.Add(winner);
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
                fixture.Calls.Add("reply");
                var text = body.GetRawText().Contains("Use beta instructions.") ? "Beta reply" : "Terra reply";
                return Response($$"""
                    data: {"type":"response.output_text.delta","item_id":"reply","output_index":0,"content_index":0,"delta":"{{text}}"}

                    data: {"type":"response.completed"}

                    [DONE]
                    
                    """, "text/event-stream");
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }

        private static HttpResponseMessage Response(string text, string type = "application/json") => new(HttpStatusCode.OK)
            { Content = new StringContent(text, Encoding.UTF8, type) };
    }
}

public sealed partial class MainWindow
{
    internal async Task RunDecisionsSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count != 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        _appAgentChoices[AppAgentRole.ConversationName] = new(false);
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
        _prompt.Text = "Pick the answer model and route";
        await WaitFor(() => _send.IsEnabled);
        var turn = SendAsync();
        await WaitFor(() => _edition.Calls.Count == 1);
        Check(_chatSpinner.IsActive && _chatProgressText.Text == "Choosing a model…"
            && _dock.Children.IndexOf(_chatProgress) + 1 == _dock.Children.IndexOf(_prompt), "Model decision progress is not above the composer.");
        var gate = _edition.HoldFirstDecision!;
        _edition.HoldFirstDecision = null;
        gate.SetResult();
        await turn.WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.Calls.SequenceEqual(new[] { Edition.Terra, "/v1/responses", "reply" }) && !_chatSpinner.IsActive
            && _preferences.GatewayProtocol == ChatProtocol.ApiChat && _modelCandidates.SequenceEqual(new[] { Edition.Luna, Edition.Terra }),
            "The model winner should route the reply, not change the candidate list or manual protocol.");
        CheckReply("Terra reply", ["Decision", "Route decision"]);

        _agentMode = true;
        RefreshChatControls();
        await PickAsync(_agentPicker, "Fixture Alpha", ["remote:alpha", "remote:beta"]);
        _prompt.Text = "Pick the right agent";
        await WaitFor(() => _send.IsEnabled);
        await SendAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.Calls.Skip(3).SequenceEqual(new[] { "remote:beta", Edition.Terra, "/v1/responses", "reply" }), "Agent/model/route decisions ran out of order.");
        CheckReply("Beta reply", ["Decision", "Decision", "Route decision"]);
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
    }

    private async Task PickAsync(Button button, string firstSearch, string[] ids)
    {
        var flyout = (Flyout)button.Flyout;
        var content = (StackPanel)flyout.Content;
        var search = (TextBox)content.Children[0];
        var list = (ListView)content.Children[1];
        flyout.ShowAt(button);
        await WaitFor(() => list.IsMultiSelectCheckBoxEnabled && list.Items.Count >= 2);
        var entries = list.Items.OfType<CatalogItem>().ToArray();
        list.SelectedItems.Add(entries.Single(item => item.Id == ids[0]));
        search.Text = entries.Single(item => item.Id == ids[1]).Name;
        await WaitFor(() => list.Items.Count == 1 && list.SelectedItems.Count == 0);
        list.SelectedItems.Add(list.Items[0]);
        search.Text = firstSearch;
        await WaitFor(() => list.Items.Count == 1 && list.SelectedItems.Count == 1);
        flyout.Hide();
    }

    private void CheckReply(string text, string[] titles)
    {
        var reply = _conversation.Messages[^1];
        Check(PortableConversations.Text(reply) == text && ChatTranscript.Group(reply, true, true).OfType<ReplyActivity>().Single().Pages
            .Select(page => page.Title).SequenceEqual(titles) && ChatTranscript.Group(reply, false, true).OfType<ReplyActivity>().Count() == 0,
            "Reply decision activity or visibility did not match the turn.");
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
