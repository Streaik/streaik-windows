using System.Net;
using System.Text;
using System.Text.Json;
using Streaik.Client;

internal static class VideoChecks
{
    private static readonly CatalogItem Model = new("google/veo", "Veo", null, ["google"], "video");
    private const string Operation = "google/Protected_Job-1";

    public static async Task RunAsync(CancellationToken token)
    {
        var startReply = $$"""{"operation":"{{Operation}}"}""";
        var statusReply = """
            {"status":"completed","videos":[{"type":"url","url":"https://cdn.example.test/video.mp4"},
            {"type":"binary","mediaType":"video/mp4","data":"AQID"},{"type":"binary","mediaType":"video/webm","data":[4,5]},
            {"type":"base64","mediaType":"video/mp4","data":"Bg=="},
            {"type":"url","url":"file:///bad.mp4"},{"type":"url","url":"https://user:pass@cdn.example.test/video.mp4"},
            {"type":"binary","mediaType":"video/mp4","data":[256]},{"type":"base64","mediaType":"video/mp4","data":"not base64"},
            {"type":"base64","mediaType":"image/png","data":"AQID"}]}
            """;
        var statusCode = HttpStatusCode.OK;
        JsonElement sent = default;
        var calls = 0;
        var authenticated = new List<ApiAccess>();
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            calls++;
            Check(request.RequestUri!.Host == "gateway.example.test" && request.Headers.CacheControl!.NoStore, "gateway origin and no-store");
            if (request.Method == HttpMethod.Post)
            {
                Check(request.RequestUri.AbsolutePath == "/prefix/api/videos", "submission route");
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                sent = document.RootElement.Clone();
                return Reply(startReply, HttpStatusCode.Accepted);
            }
            Check(request.Method == HttpMethod.Get && (request.RequestUri.AbsolutePath == $"/prefix/api/videos/{Operation}"
                || request.RequestUri.AbsolutePath == "/prefix/api/videos/zebracat/Protected_Job-1"), "status route");
            return Reply(statusReply, statusCode);
        }));
        var api = new StreaikApi(http, new("https://gateway.example.test/prefix/"), (_, access, _) =>
        { authenticated.Add(access); return ValueTask.CompletedTask; });
        var reference = VideoLink.Parse("https://cdn.example.test/private-reference")!;
        var draft = new VideoDraft(" Move the camera. ", [new VideoFile("private.wav", "audio/wav", [1, 2, 3]), reference],
            new("first.png", "image/png", [4]), new("last.png", "image/png", [5]));
        var settings = new VideoSettings { Resolution = " 720P ", AspectRatio = "16:9", Count = 5, MaxVideosPerCall = 2, Duration = 5.5,
            Fps = 24, GenerateAudio = false, Seed = -4, ByProvider = new() { ["google"] = new() { ["option"] = true }, ["other"] = new() { ["omit"] = true } } };
        Check(settings.Batches().SequenceEqual(new int?[] { 2, 2, 1 }) && new VideoSettings().Batches().SequenceEqual(new int?[] { null }), "batch sizes and omitted default count");
        Check(await api.StartVideoAsync(Model, draft, settings, 2, token) == Operation, "accepted operation");
        Check(sent.GetProperty("model").ValueEquals(Model.Id) && sent.GetProperty("prompt").ValueEquals("Move the camera."), "qualified model and prompt");
        Check(sent.GetProperty("resolution").ValueEquals("1280x720") && sent.GetProperty("aspectRatio").ValueEquals("16:9")
            && sent.GetProperty("duration").GetDouble() == 5.5 && sent.GetProperty("fps").GetInt32() == 24 && sent.GetProperty("n").GetInt32() == 2
            && sent.GetProperty("seed").GetInt32() == -4 && !sent.GetProperty("generateAudio").GetBoolean(), "common options");
        Check(sent.GetProperty("providerOptions").EnumerateObject().Select(item => item.Name).SequenceEqual(["google"]) && !sent.TryGetProperty("maxVideosPerCall", out _), "only selected provider options");
        var refs = sent.GetProperty("inputReferences");
        var frames = sent.GetProperty("frameImages");
        Check(refs[0].GetProperty("type").ValueEquals("file") && refs[0].GetProperty("mediaType").ValueEquals("audio/wav")
            && refs[0].GetProperty("data").ValueEquals("AQID") && refs[1].GetProperty("type").ValueEquals("url") && refs[1].GetProperty("url").ValueEquals(reference.Name)
            && frames[0].GetProperty("frameType").ValueEquals("first_frame") && frames[1].GetProperty("frameType").ValueEquals("last_frame"), "file, URL and ordered frames");
        var completed = await api.GetVideoStatusAsync(Operation, token);
        Check(authenticated.Count == 2 && authenticated.All(access => access is { Operation: ApiOperation.Video, Provider: "google" })
            && authenticated[0].Item == Model && authenticated[1].Item is null, "provider auth for submit and poll");
        var assets = completed.Videos!;
        Check(assets.Count == 4 && assets[0].Url!.Host == "cdn.example.test" && assets[1].Bytes!.SequenceEqual(new byte[] { 1, 2, 3 })
            && assets[2].Bytes!.SequenceEqual(new byte[] { 4, 5 }) && assets[3].Bytes!.SequenceEqual(new byte[] { 6 }), "safe URL and inline outputs");
        Check(calls == 2, "no gateway-side fetch of results");
        await Fails(() => api.GetVideoStatusAsync("https://any.invalid/operation", token));
        await Fails(() => api.GetVideoStatusAsync("google/token/../other", token));
        await Fails(() => api.StartVideoAsync(Model, draft with { FirstFrame = new("large.png", "image/png", new byte[VideoDraft.ByteLimit]) }, settings, 2, token));
        Check(calls == 2, "validation before HTTP");
        startReply = """{"operation":"other/Protected_Job-1"}""";
        await Fails(() => api.StartVideoAsync(Model, new("plain prompt", []), new(), null, token));
        Check(sent.EnumerateObject().Select(item => item.Name).SequenceEqual(["model", "prompt"]), "absent defaults and empty media omitted");
        statusReply = """{"status":"pending"}""";
        Check((await api.GetVideoStatusAsync(Operation, token)).Pending, "pending result");
        const string zebraOperation = "zebracat/Protected_Job-1";
        statusReply = """{"status":"pending","providerMetadata":{"zebracat":{"phase":"plan_ready","poll_after_s":null}}}""";
        var beforePause = calls;
        var pause = await VideoPolling.WaitAsync(ct => api.GetVideoStatusAsync(zebraOperation, ct), _ => { }, token, TimeSpan.Zero);
        Check(pause is { Pending: true, WaitingForAction: true } && calls == beforePause + 1, "Zebracat pause stops automatic polling without completing the job");
        statusReply = """{"status":"pending","providerMetadata":{"zebracat":{"phase":"rendering","poll_after_s":2.5}}}""";
        var rendering = await api.GetVideoStatusAsync(zebraOperation, token);
        Check(rendering.Pending && !rendering.WaitingForAction && rendering.PollAfter == TimeSpan.FromSeconds(2.5), "Zebracat resumes on the same operation and retains the polling hint");
        statusReply = """{"status":"error","error":"Provider rejected the prompt."}""";
        Check((await api.GetVideoStatusAsync(Operation, token)).Error == "Provider rejected the prompt.", "terminal error");
        statusReply = """{"status":"completed","videos":[]}""";
        Check((await api.GetVideoStatusAsync(Operation, token)).Error is not null, "no playable result");
        statusCode = HttpStatusCode.NotFound;
        Check((await api.GetVideoStatusAsync(Operation, token)).Error is not null, "expired operation stops polling");

        var selector = VideoModelSelection.Request(DecisionEndpoint.V1, "openai/selector", "Choose", [Model, new("kling/video", "Kling", null, [], "video")], draft, settings);
        Check(selector.Choices.Select(option => option.Value).SequenceEqual([Model.Id, "kling/video"]) && selector.Input.GetRawText() is { } input
            && input.Contains("\"references\":2", StringComparison.Ordinal) && !input.Contains("private", StringComparison.Ordinal) && !input.Contains("AQID", StringComparison.Ordinal),
            "decision receives candidates and input shape, not reference bytes or links");

        var polling = 0;
        var notices = new List<bool>();
        var result = await VideoPolling.WaitAsync(_ => ++polling switch
        {
            1 => throw new HttpRequestException(), 2 => Task.FromResult(new VideoResult()), _ => Task.FromResult(completed)
        }, notices.Add, token, TimeSpan.Zero);
        Check(result == completed && polling == 3 && notices.SequenceEqual([true, false]), "retries and stops after completion");
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                await VideoPolling.WaitAsync(_ => { cancel.Cancel(); return Task.FromResult(new VideoResult()); }, _ => { }, cancel.Token);
                throw new InvalidOperationException("Canceled polling continued.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }

        var folder = Path.Combine(Path.GetTempPath(), "streaik-video-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var local = new LocalState(folder);
            local.SaveVideoSettings("a", settings);
            Check(local.ReadVideoSettings("a").Resolution == "1280x720" && local.ReadVideoSettings("b").Count is null, "settings profiles");
            var library = local.VideoLibrary("a", api.VideoGatewayScope);
            var job = new VideoJob(Guid.NewGuid(), DateTimeOffset.UtcNow, Model.Id, draft.Prompt, Operation);
            await library.SaveAsync(job);
            Check((await local.VideoLibrary("a", api.VideoGatewayScope).ListAsync(token)).Single() == job
                && (await local.VideoLibrary("b", api.VideoGatewayScope).ListAsync(token)).Count == 0
                && (await local.VideoLibrary("a", "bundled").ListAsync(token)).Count == 0, "resume under original profile and gateway only");
            await library.SaveAsync(job with { Operation = null, Videos = assets });
            var saved = (await library.ListAsync(token)).Single();
            Check(saved.Operation is null && saved.Videos is { Count: 4 } && saved.Videos[0].Url == assets[0].Url
                && (await File.ReadAllBytesAsync(saved.Videos[1].Path!, token)).SequenceEqual(assets[1].Bytes!), "persisted video file and URL replaced pending manifest");
            var manifest = File.ReadAllText(Directory.EnumerateFiles(folder, job.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single());
            Check(!manifest.Contains(Operation, StringComparison.Ordinal) && !manifest.Contains(reference.Name, StringComparison.Ordinal)
                && !manifest.Contains("AQID", StringComparison.Ordinal), "completed manifest excludes operation token, inputs and inline bytes");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static async Task Fails(Func<Task> action)
    {
        try { await action(); }
        catch (ClientFailure) { return; }
        throw new InvalidOperationException("Expected a video request validation failure.");
    }

    private static HttpResponseMessage Reply(string json, HttpStatusCode status) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("Videos: " + message); }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
