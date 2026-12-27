using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Client;
using Streaik.Vercel.Models;
using static Streaik.Client.ContentCollection;

internal static class ContentStorageChecks
{
    private static readonly Uri Base = new("https://content.example.test/shared/");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGNgAAAAAgAB48AhfAAAAABJRU5ErkJggg==";

    public static async Task RunAsync(CancellationToken token)
    {
        using var fixture = new Fixture();
        using var http = new HttpClient(fixture, disposeHandler: false);
        using var cache = new ContentMediaCache();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var client = new ContentClient(http, Base, _ => Task.FromResult("first-account"));
        var second = new ContentClient(http, Base, _ => Task.FromResult("second-account"));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var state = new LocalState(folder.FullName);
            Assert(!state.PrefersLocalContent("profile", Base), "Central default");
            state.SaveContentPreference("profile", Base, local: true);
            Assert(new LocalState(folder.FullName).PrefersLocalContent("profile", Base)
                && !state.PrefersLocalContent("another", Base) && !state.PrefersLocalContent("profile", new("https://content.example.test/other/")), "profile/host preference isolation");

            var local = new ConversationLibrary(state, "profile");
            var central = new ConversationLibrary(state, "profile", client, lifetime.Token);
            var exchange = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "web-conversation.json"), token))!;
            // The import fixture has a portable file ID that the Content API does not accept as a record ID.
            exchange["id"] = "browser-conversation-01";
            var web = exchange.ToJsonString();
            var conversation = PortableConversations.Parse(web);
            fixture.Seed("first-account", "conversations", web);
            var savedHere = new Conversation { Name = "Local only", Messages = [PortableConversations.TextMessage(Role.user, "Windows local")] };
            await local.SaveAsync(savedHere, token);
            var opened = (await central.ListAsync(token)).Single();
            Assert(fixture.FollowedCursor && opened.Id == conversation.Id && (await local.ListAsync(token)).Single().Id == savedHere.Id
                && (await second.ListAsync(Conversations, token)).Count == 0, "cursor, mode and account isolation");
            var stale = (await central.FindAsync(opened.Id, token))!;
            opened.Pinned = !opened.Pinned;
            await central.SaveAsync(opened, token);
            var written = fixture.Read("first-account", "conversations", opened.Id);
            Assert(JsonNode.DeepEquals(written["messages"], JsonNode.Parse(web)!["messages"]), "Vercel replay metadata round trip");
            await Reject(() => central.SaveAsync(stale, token), "changed");
            await Reject(() => central.DeleteAsync(stale, token), "changed");

            fixture.DenyWrites = true;
            var refused = new Conversation { Messages = [PortableConversations.TextMessage(Role.user, "Rejected Central write")] };
            await Reject(() => central.SaveAsync(refused, token), "access was denied");
            Assert(await local.FindAsync(refused.Id, token) is null && await central.FindAsync(refused.Id, token) is null, "no fallback write");
            fixture.DenyWrites = false;

            var images = new CentralImageLibrary(client, cache, lifetime.Token);
            var imageResponse = JsonNode.Parse("""
                {"warnings":[],"response":{"modelId":"echo/image","timestamp":"2026-12-11T12:00:00Z"},"providerMetadata":{"gateway":{"cost":0.05},"provider":{"custom":42}}}
                """)!.AsObject();
            imageResponse["images"] = new JsonArray(Png);
            fixture.Seed("first-account", "images", new JsonObject { ["id"] = "web-image", ["imageResponse"] = imageResponse.DeepClone() }.ToJsonString());
            var image = (await images.ListAsync(token)).Single();
            Assert(image.Cost == 0.05 && image.Model == "echo/image" && File.ReadAllBytes(image.Path).SequenceEqual(Convert.FromBase64String(Png)), "web image and bytes");
            var batch = new ImageBatch([new(Convert.FromBase64String(Png), ".png")], [], image.Model, Stamp,
                imageResponse, new());
            await images.SaveAsync(batch, image.Model, ImageRoute.ApiImages, new("a prompt", []));
            Assert(fixture.LastWrite!["imageResponse"]!["images"]![0]!.GetValue<string>().StartsWith("data:image/png;base64,", StringComparison.Ordinal)
                && (int)fixture.LastWrite["imageResponse"]!["providerMetadata"]!["provider"]!["custom"]! == 42, "Windows image web envelope and provider metadata");

            var speech = new CentralSpeechLibrary(client, cache, lifetime.Token);
            fixture.Seed("first-account", "speech", """{"id":"web-speech","title":"Reading","text":"Reading the entire script.","model":"echo/speak","timestamp":"2026-12-11T12:00:00Z","audio":"data:audio/mpeg;base64,AQID","format":"mp3"}""");
            var clip = (await speech.ListAsync(token)).Single();
            Assert(clip is { CanPlay: true, Title: "Reading", DisplayText: "Reading the entire script." }
                && File.ReadAllBytes(speech.AudioPath(clip)).SequenceEqual(new byte[] { 1, 2, 3 }), "web speech, searchable text, and audio");
            await speech.RemoveAsync(clip, token);
            await speech.SaveAsync(new(Guid.NewGuid(), "Windows speech", clip.Model, Stamp, "audio/mpeg", "mp3") { Text = "Full text" }, [1, 2, 3], token);
            Assert((string?)fixture.LastWrite!["speechResponse"]!["audio"]!["base64"] == "AQID" && fixture.LastWrite["audio"] is null
                && fixture.LastWrite["timestamp"]!.GetValue<string>().EndsWith('Z')
                && (string?)fixture.LastWrite["text"] == "Full text", "Windows speech wire format");

            var transcriptions = new CentralTranscriptionLibrary(client, lifetime.Token);
            fixture.Seed("first-account", "transcriptions", """{"id":"web-transcription","model":"echo/listen","name":"Recording","timestamp":1796990400000,"transcript":{"text":"hello","segments":[{"text":"hello","startSecond":0,"endSecond":1,"speaker":"A"}],"providerMetadata":{"echo":{"id":"native-id"}},"transcriptionResponse":{"words":[{"text":"hello"}],"usage":{"audio_ms":1000,"native":{"billable":false}},"providerMetadata":{"gateway":{"cost":0}}}},"audio":"data:audio/wav;base64,AQID"}""");
            var entry = (await transcriptions.ListAsync(token)).Single();
            Assert(entry.SourceName == "Recording" && entry.Transcript.Segments.Single().Speaker == "A", "web transcription and segments");
            var (words, usage) = entry.Transcript.Details();
            Assert(words?[0].GetProperty("text").ValueEquals("hello") == true && usage?.GetProperty("audio_ms").GetInt32() == 1000
                && entry.Transcript.GatewayCost == 0 && new Transcript("", []).GatewayCost is null, "older transcripts fall back to the original response");
            var newId = Guid.NewGuid();
            await transcriptions.SaveAsync(entry with { Id = newId, Timestamp = Stamp, Transcript = entry.Transcript with
                { Words = words, Usage = usage, TranscriptionResponse = null } }, token);
            Assert((string?)fixture.LastWrite!["name"] == "Recording" && (long?)fixture.LastWrite["timestamp"] == Stamp.ToUnixTimeMilliseconds()
                && (string?)fixture.LastWrite["transcript"]!["providerMetadata"]!["echo"]!["id"] == "native-id"
                && (bool?)fixture.LastWrite["transcript"]!["transcriptionResponse"]!["usage"]!["native"]!["billable"] == false,
                "Windows transcript wire format, provider metadata, and native usage");
            var reopened = (await transcriptions.ListAsync(token)).Single(item => item.Id == newId).Transcript;
            Assert(JsonElement.DeepEquals(reopened.Usage!.Value, usage!.Value) && JsonElement.DeepEquals(reopened.Words!.Value, words!.Value),
                "cloud transcript preserves raw usage and words on reopen");
            await transcriptions.DeleteAsync(entry, token);

            var videos = new CentralVideoLibrary(client, "https://gateway.example.test/", cache, lifetime.Token);
            fixture.Seed("first-account", "videos", """{"id":"web-video","status":"pending","model":"echo/video","prompt":"waves","startedAt":1796990400000,"operation":"echo/opaque_ref","extension":42}""");
            var pending = (await videos.ListAsync(token)).Single();
            Assert(videos.CanResume(pending), "web pending job");
            var finished = await videos.SaveAsync(pending with { Operation = null, Videos = [new(MediaType: "video/mp4", Bytes: [1, 2, 3]), new(Url: new("https://video.example.test/clip.mp4"))] });
            Assert((string?)fixture.LastWrite!["status"] == "completed" && (int?)fixture.LastWrite["extension"] == 42
                && (string?)fixture.LastWrite["videos"]![0]!["blob"] == "data:video/mp4;base64,AQID" && fixture.LastWrite["operation"] is null, "completed video wire format");
            Assert(File.ReadAllBytes(finished.Videos![0].Path!).SequenceEqual(new byte[] { 1, 2, 3 }) && finished.Videos[1].Url is not null, "video assets");
            await Reject(() => videos.SaveAsync(pending with { Operation = null, Error = "stale poll" }), "changed");
            var otherGateway = new CentralVideoLibrary(client, "https://other.example.test/", cache, lifetime.Token);
            var windowsPending = await videos.SaveAsync(new(Guid.NewGuid(), Stamp, "echo/video", "test", "echo/opaque_ref"));
            Assert(videos.CanResume(windowsPending) && !otherGateway.CanResume(windowsPending), "video gateway binding");
            await videos.SaveAsync(windowsPending with { Operation = null, Error = "generation failed" });
            Assert((string?)fixture.LastWrite!["status"] == "error", "failed video wire format");

            await central.DeleteAsync(opened, token);
            Assert(await central.FindAsync(opened.Id, token) is null && await local.FindAsync(savedHere.Id, token) is not null, "delete is limited to the active store");
            lifetime.Cancel();
            try { await central.SaveAsync(refused, token); throw new InvalidOperationException("Switched storage session could still write."); }
            catch (OperationCanceledException) { }
            Assert(await second.FindAsync(Conversations, refused.Id, token) is null, "cancelled write stayed out of another account");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch (ContentStorageFailure error) when (error.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException($"Expected Content storage error: {message}");
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"Central storage contract: {name}");
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly Dictionary<(string Owner, string Kind, string Id), (string Body, int Version)> _records = [];
        private int _version;
        public bool FollowedCursor;
        public bool DenyWrites;
        public JsonNode? LastWrite;

        public void Seed(string owner, string kind, string body) => _records[(owner, kind, JsonNode.Parse(body)!["id"]!.GetValue<string>())] = (body, ++_version);
        public JsonNode Read(string owner, string kind, string id) => JsonNode.Parse(_records[(owner, kind, id)].Body)!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var address = request.RequestUri!;
            var path = address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Assert(address.Host == Base.Host && path is ["shared", "v1", _, ..] && request.Headers.Authorization?.Scheme == "Bearer", "Content endpoint and authorization");
            var owner = request.Headers.Authorization!.Parameter!;
            var kind = path[2];
            var body = request.Content is { } content ? await content.ReadAsStringAsync(token) : null;
            lock (_records)
            {
                if (request.Method == HttpMethod.Get && path.Length == 3)
                {
                    if (address.Query.Length == 0) return Reply(HttpStatusCode.OK, """{"items":[],"nextCursor":"next / +"}""");
                    Assert(address.Query == "?cursor=next%20%2F%20%2B", "opaque cursor encoding");
                    FollowedCursor = true;
                    var items = _records.Keys.Where(key => key.Owner == owner && key.Kind == kind).Select(key => new { id = key.Id });
                    return Reply(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { items, nextCursor = (string?)null }));
                }
                var id = path.Length == 4 ? path[3] : JsonNode.Parse(body!)!["id"]!.GetValue<string>();
                var key = (owner, kind, id);
                var found = _records.TryGetValue(key, out var record);
                if (request.Method == HttpMethod.Get) return found ? Reply(HttpStatusCode.OK, record.Body, record.Version) : Reply(HttpStatusCode.NotFound);
                if (DenyWrites) return Reply(HttpStatusCode.Forbidden);
                if (request.Method == HttpMethod.Post && found) return Reply(HttpStatusCode.Conflict);
                if (request.Method != HttpMethod.Post && (!found || request.Headers.IfMatch.SingleOrDefault()?.Tag != Tag(record.Version)))
                    return Reply(found ? HttpStatusCode.PreconditionFailed : HttpStatusCode.NotFound);
                if (request.Method == HttpMethod.Delete) { _records.Remove(key); return Reply(HttpStatusCode.NoContent); }
                LastWrite = JsonNode.Parse(body!);
                _records[key] = (body!, ++_version);
                return request.Method == HttpMethod.Post ? Reply(HttpStatusCode.Created, body, _version) : Reply(HttpStatusCode.NoContent, revision: _version);
            }
        }

        private static string Tag(int revision) => $"\"v{revision}\"";
        private static HttpResponseMessage Reply(HttpStatusCode status, string? json = null, int? revision = null)
        {
            var response = new HttpResponseMessage(status);
            if (json is not null) response.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (revision is { } version) response.Headers.ETag = new EntityTagHeaderValue(Tag(version));
            return response;
        }
    }
}
