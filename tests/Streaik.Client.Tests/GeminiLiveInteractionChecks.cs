using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Streaik.Client;
using Streaik.Vercel.Models;

internal static class GeminiLiveInteractionChecks
{
    private const string Url = "https://generativelanguage.googleapis.com/v1beta/interactions/fixture-id";

    internal static async Task RunAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var key = "auth_tokens/" + new string('a', 64);
        var credential = JsonSerializer.SerializeToElement(new { url = Url, token = key, expiresAt = now.ToUnixTimeSeconds() + 60 });
        var target = GeminiLiveInteractionSetup.ReadTarget(credential, now);
        Check(target.Id == "fixture-id" && target.Uri.AbsoluteUri == GeminiLiveInteractionSetup.Endpoint + "?auth_token=" + Uri.EscapeDataString(key), "scoped WebSocket handshake");
        foreach (var url in new[] { Url + "?other=1", Url + "#fragment", Url.Replace("googleapis.com", "example.test") })
        {
            var invalid = JsonSerializer.SerializeToElement(new { url, token = key, expiresAt = now.ToUnixTimeSeconds() + 60 });
            try { GeminiLiveInteractionSetup.ReadTarget(invalid, now); throw new InvalidOperationException("Accepted an invalid Google credential."); }
            catch (ClientFailure) { }
        }

        await CheckSessionAsync(RealtimeChatModels.Live);
        await CheckSessionAsync(RealtimeChatModels.Duplex);

        async Task CheckSessionAsync(string id)
        {
            var duplex = id == RealtimeChatModels.Duplex;
            var model = new CatalogItem(id, "Google Voice", null, ["google"], "audio") { Tags = ["realtime", "video"] };
            Check(model.SupportsChat() && model.SupportsCamera() && !(model with { Type = "speech" }).SupportsChat(), "realtime audio discovery");
            var invoked = 0;
            var tool = new LocalTool("lookup", "Looks up a fixture", JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, required = Array.Empty<string>() }), (_, _, _) =>
            {
                Interlocked.Increment(ref invoked);
                return ValueTask.FromResult<object>(new { found = true });
            });
            var context = new LocalToolContext([model], new LocalState(Path.GetTempPath()), "fixture", "chat",
                (_, _) => throw new InvalidOperationException("The Gemini tool must not prompt for approval."));
            var seed = GeminiLiveInteractionSetup.Build([PortableConversations.TextMessage(Role.user, "earlier message")], "Be concise", [tool]);
            Check(seed["input_mode"]!.GetValue<string>() == "silent" && seed["input"]![0]!["type"]!.GetValue<string>() == "user_input"
                && seed["tools"]![0]!["name"]!.GetValue<string>() == "lookup", "native setup preserves history and declared tools");
            Check((string?)seed["generation_config"]?["thinking_level"] == "low", "preserve default tool thinking");
            var customizable = GeminiLiveInteractionSetup.Build([], null, [], new(" voice_custom ", " nl-NL "), ChatReasoningLevel.High);
            var generation = customizable["generation_config"];
            Check((string?)generation?["thinking_level"] == "high" && (string?)generation?["speech_config"]?[0]?["voice"] == "voice_custom"
                && (string?)generation?["speech_config"]?[0]?["language"] == "nl-NL", "native speech and reasoning settings do not require tools");

            var sent = Channel.CreateUnbounded<JsonElement>();
            var sockets = Enumerable.Range(0, 2).Select(_ => new RealtimeTranscriptionChecks.ScriptedSocket
                { OnSend = frame => sent.Writer.TryWrite(frame.Clone()) }).ToArray();
            foreach (var socket in sockets) socket.Push("""{"event_type":"interaction.connected"}""", fragment: true);
            var opened = 0;
            await using var session = await GeminiLiveInteraction.StartAsync(model, target.Id,
                _ => Task.FromResult<WebSocket>(sockets[opened++]), new Dictionary<string, LocalTool> { [tool.Name] = tool }, context, new(), token, token);
            Check((await NextAsync("interaction.connect")).GetProperty("id").GetString() == target.Id, "only attaches to pre-created interaction");
            var rows = new ConcurrentQueue<UIMessage>();
            var receiving = session.ReceiveTurnsAsync(new InlineProgress(value => { if (value.Message is { } message) rows.Enqueue(message); }));
            Check(await session.SendPromptAsync("typed message") != duplex, "typed messages are Live 1 only");
            if (duplex)
            {
                var chunk = (await NextAsync("input.audio.append")).GetProperty("data").GetBytesFromBase64();
                Check(chunk.Length == 1280 && chunk.All(sample => sample == 0), "paced valid silence with the microphone off");
            }
            else Check((await NextAsync("input")).GetProperty("content")[0].GetProperty("text").GetString() == "typed message", "native text input");

            const string call = """{"event_type":"function_call","call_id":"c1","name":"lookup","arguments":{}}""";
            sockets[0].Push(call);
            var result = await NextAsync("function_result");
            Check(result.GetProperty("call_id").GetString() == "c1" && result.GetProperty("name").GetString() == "lookup" &&
                !result.GetProperty("is_error").GetBoolean(), "immediate native function result without approval or end of turn");
            sockets[0].Push("""{"event_type":"output.transcript.start","transcript_id":"u","source":"user"}""");
            sockets[0].Push("""{"event_type":"output.transcript.delta","transcript_id":"u","transcription_type":"interim","text":"unconfirmed"}""");
            sockets[0].Push("""{"event_type":"output.transcript.delta","transcript_id":"u","transcription_type":"final","text":"hello"}""");
            sockets[0].Push("""{"event_type":"output.transcript.stop","transcript_id":"u"}""");
            sockets[0].Push("""{"event_type":"interaction.requires_reconnection"}""");
            await NextAsync("interaction.disconnect");
            Check((await NextAsync("interaction.connect")).GetProperty("id").GetString() == target.Id, "reconnects with the same interaction ID");
            sockets[1].Push(call);
            sockets[1].Push("""{"event_type":"output.transcript.stop","transcript_id":"u"}""");
            sockets[1].Push("""{"event_type":"output.transcript.start","transcript_id":"m","source":"model"}""");
            sockets[1].Push("""{"event_type":"output.transcript.delta","transcript_id":"m","transcription_type":"final","text":"hi"}""");
            sockets[1].Push("""{"event_type":"output.transcript.stop","transcript_id":"m"}""");
            session.Stop();
            await NextAsync("interaction.complete");
            sockets[1].Push("""{"event_type":"interaction.completed"}""");
            await receiving.WaitAsync(token);
            Check(invoked == 1 && rows.Count(row => row.Parts.OfType<ToolInvocationPart>().Any(part => part.State == "output-available")) == 1, "tool call persisted once");
            Check(rows.Where(row => row.Parts.OfType<TextUIPart>().Any()).Select(PortableConversations.Text).SequenceEqual(["hello", "hi"]),
                "user and model final transcripts are normal portable messages");

            async Task<JsonElement> NextAsync(string kind)
            {
                while (true)
                {
                    var next = await sent.Reader.ReadAsync(token);
                    if (next.GetProperty("event_type").GetString() == kind) return next;
                }
            }
        }
    }

    private static void Check(bool condition, string label)
    { if (!condition) throw new InvalidOperationException("Gemini Live Interactions: " + label); }

    private sealed class InlineProgress(Action<RealtimeChatUpdate> report) : IProgress<RealtimeChatUpdate>
    { public void Report(RealtimeChatUpdate value) => report(value); }
}
