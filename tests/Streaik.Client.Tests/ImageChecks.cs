using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.Client;

internal static class ImageChecks
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aJwAAAABJRU5ErkJggg==";
    private static readonly CatalogItem OpenAI = new("openai/gpt-image-2.6-sunburst", "GPT Image", null, ["openai"], "image");
    private static readonly CatalogItem DallE = new("openai/dall-e-3", "DALL·E 3", null, ["openai"], "image");
    private static readonly CatalogItem Other = new("other/image", "Other image model", null, ["other"], "image");
    private static readonly ImageFile File = new("reference.png", "image/png", Convert.FromBase64String(Png));
    private static readonly ImageLink Link = new(new("https://example.test/reference.png"));
    private static readonly ImageDraft Prompt = new(" A harbor ", []);

    public static async Task RunAsync(CancellationToken token, bool validateForms = false)
    {
        var settings = new ImageSettings
        {
            Vercel = new("1536x1024", "16:9", Count: 2, MaxPerCall: 2, Seed: 123), Native = new("1024x1024", Count: 2),
            OpenAI = new() { Quality = "high", Format = "webp", Compression = 80, Fidelity = "high", FrameCount = 3, DallEQuality = "hd", DallEStyle = "natural" }
        };
        var edit = new ImageDraft("Lighten it", [File, Link], File);
        var (editable, editIssue) = ImageModelSelection.Eligible([DallE, OpenAI, Other], ImageRoute.ApiImages, edit, settings);
        Check(editIssue is null && editable.SequenceEqual([OpenAI, Other]), "Offer only image models that can satisfy the selected route and draft.");
        var (blocked, issue) = ImageModelSelection.Eligible([DallE], ImageRoute.ApiImages, edit, settings);
        Check(blocked.Length == 0 && issue?.Contains("does not support image editing") == true, "Explain why no candidate is eligible.");
        var decision = ImageModelSelection.Request(DecisionEndpoint.V1, "echo/selector", "Choose an image model", editable, ImageRoute.ApiImages, edit, settings);
        using (var evidence = JsonDocument.Parse(decision.Input))
        {
            var input = evidence.RootElement;
            Check(decision.Choices.Select(choice => choice.Value).SequenceEqual([OpenAI.Id, Other.Id])
                && input.GetProperty("operation").ValueEquals("edit") && input.GetProperty("references").GetInt32() == 2
                && input.GetProperty("mask").GetBoolean() && input.GetProperty("prompt").ValueEquals("Lighten it")
                && !decision.Input.Contains(Link.Url.AbsoluteUri) && !decision.Input.Contains(File.Name) && !decision.Input.Contains(Png),
                "Image Decisions must use the prompt and request shape without transmitting attachments to the selector.");
        }

        var vercel = await Send(ImageRoute.ApiImages, OpenAI, edit, settings, 2, async request =>
        {
            var body = await Json(request);
            Check(body.GetProperty("size").GetString() == "1536x1024" && body.GetProperty("n").GetInt32() == 2, "Vercel uses its own count and size.");
            var files = body.GetProperty("files");
            Check(files[0].GetProperty("data").GetString() == Png && files[0].GetProperty("mediaType").GetString() == "image/png"
                && files[1].GetProperty("url").GetString() == Link.Url.AbsoluteUri && body.GetProperty("mask").GetProperty("type").GetString() == "file", "Vercel edit references and mask.");
            var options = body.GetProperty("providerOptions").GetProperty("openai");
            Check(options.GetProperty("quality").GetString() == "high" && options.GetProperty("output_compression").GetInt32() == 80
                && !options.TryGetProperty("frame_count", out _) && !options.TryGetProperty("input_fidelity", out _)
                && !body.TryGetProperty("aspectRatio", out _) && !body.TryGetProperty("seed", out _), "Provider-scoped/conditional Vercel options.");
            return VercelResponse();
        }, token);
        Check(vercel.Images.Count == 2 && vercel.Images.All(image => image.Extension == ".png" && image.Bytes.SequenceEqual(File.Bytes))
            && vercel.Warnings.SequenceEqual(["The image was resized."]) && vercel.ModelId == "fixture/image", "Vercel results and warnings.");

        await Send(ImageRoute.ApiImages, Other, Prompt, settings, 1, async request =>
        {
            var body = await Json(request);
            Check(body.GetProperty("prompt").GetString() == "A harbor" && body.GetProperty("seed").GetInt32() == 123
                && body.GetProperty("aspectRatio").GetString() == "16:9" && !body.TryGetProperty("providerOptions", out _)
                && !body.TryGetProperty("files", out _), "Vercel generation must not leak OpenAI options onto other providers.");
            return VercelResponse();
        }, token);

        var native = await Send(ImageRoute.Generations, OpenAI, Prompt, settings, 2, async request =>
        {
            var body = await Json(request);
            Check(body.GetProperty("model").GetString() == OpenAI.Id && body.GetProperty("size").GetString() == "1024x1024"
                && body.GetProperty("quality").GetString() == "high" && body.GetProperty("output_compression").GetInt32() == 80
                && !body.TryGetProperty("response_format", out _) && !body.TryGetProperty("providerOptions", out _)
                && !body.TryGetProperty("aspectRatio", out _) && !body.TryGetProperty("seed", out _), "GPT Image generation must use flat fields and omit response_format (HTTP 400 regression).");
            return NativeResponse();
        }, token);
        Check(native.Images.Count == 2 && native.ModelId == OpenAI.Id && native.Warnings.Count == 0, "Native results should include all images.");

        await Send(ImageRoute.Generations, DallE, Prompt, settings, 2, async request =>
        {
            var body = await Json(request);
            Check(body.GetProperty("response_format").GetString() == "b64_json" && body.GetProperty("quality").GetString() == "hd"
                && body.GetProperty("style").GetString() == "natural" && !body.TryGetProperty("output_format", out _), "Legacy DALL·E options and base64 response.");
            if (validateForms)
                ProviderFormSchemas.AssertOutput("openai", "image", DallE.Id, new
                {
                    n = body.GetProperty("n"), size = body.GetProperty("size"),
                    quality = body.GetProperty("quality"), style = body.GetProperty("style")
                }, "/" + ImageRoute.Generations.Path());
            return NativeResponse();
        }, token);

        await Send(ImageRoute.Edits, OpenAI, edit, settings, 2, async request =>
        {
            var body = await Json(request);
            var images = body.GetProperty("images");
            Check(images[0].GetProperty("image_url").GetString() == "data:image/png;base64," + Png && images[1].GetProperty("image_url").GetString() == Link.Url.AbsoluteUri
                && body.GetProperty("mask").GetProperty("image_url").GetString() == "data:image/png;base64," + Png, "Native JSON edit references and mask.");
            return NativeResponse();
        }, token);

        await Send(ImageRoute.Edits, OpenAI, edit with { References = [File] }, settings, 2, async request =>
        {
            Check(request.Content is MultipartFormDataContent, "File-only edits should be multipart.");
            var form = ((MultipartFormDataContent)request.Content!).ToLookup(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            Check(form["image[]"].Single().Headers.ContentType?.MediaType == "image/png"
                && form["mask"].Single().Headers.ContentDisposition?.FileName?.Trim('"') == "reference.png"
                && await form["output_compression"].Single().ReadAsStringAsync(token) == "80"
                && (await form["image[]"].Single().ReadAsByteArrayAsync(token)).SequenceEqual(File.Bytes), "Native multipart edit fields, filenames and bytes.");
            return NativeResponse();
        }, token);

        var markup = edit with { References = [File], Mask = null, Markup = File };
        var marked = await Send(ImageRoute.Edits, OpenAI, markup, settings, 2, async request =>
        {
            var body = await Json(request);
            Check(body.GetProperty("markup").GetProperty("image_url").GetString() == "data:image/png;base64," + Png, "A markup attachment uses the JSON edit contract.");
            return NativeResponse();
        }, token);

        Check(ImageRoutes.Issue(ImageRoute.Edits, OpenAI.Id, Prompt, settings)?.Contains("reference image") == true
            && ImageRoutes.Issue(ImageRoute.Generations, OpenAI.Id, edit with { Mask = null }, settings)?.Contains("Remove attachments") == true
            && ImageRoutes.Issue(ImageRoute.ApiImages, DallE.Id, edit, settings)?.Contains("does not support image editing") == true
            && ImageRoutes.Issue(ImageRoute.Edits, OpenAI.Id, edit with { Markup = File }, settings)?.Contains("either a mask or a markup") == true,
            "Route settings must block invalid sends without dropping the references.");
        Check(ImageRoutes.Batches(ImageRoute.ApiImages, OpenAI.Id, settings with { Vercel = settings.Vercel with { Count = 7, MaxPerCall = 3 } }).SequenceEqual([3, 3, 1])
            && ImageRoutes.Batches(ImageRoute.ApiImages, Other.Id, settings).SequenceEqual([1, 1])
            && ImageRoutes.Batches(ImageRoute.Generations, OpenAI.Id, settings).SequenceEqual([2]), "Web-compatible batching and route separation.");
        Check(ImageLink.TryParse(" https://example.test/image.png ", out _) && !ImageLink.TryParse("file:///photo.png", out _)
            && !ImageLink.TryParse("https://user:secret@example.test/photo.png", out _), "Validate reference URL scheme and credentials.");

        try
        {
            await Send(ImageRoute.Generations, OpenAI, Prompt, settings, 2, _ => Task.FromResult(Response(new { data = new[] { new { url = Link.Url.AbsoluteUri } } })), token);
            throw new InvalidOperationException("URL-only results must be rejected, never fetched.");
        }
        catch (ClientFailure error) when (error.Message.Contains("embedded images")) { }

        var directory = Path.Combine(Path.GetTempPath(), "streaik-image-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new LocalState(directory);
            state.Save(new Preferences { GatewayProtocol = ChatProtocol.Messages });
            state.SaveImagePreferences("one", new() { Route = ImageRoute.Edits, Settings = settings });
            Check(state.ReadImagePreferences("one") == new ImagePreferences { Route = ImageRoute.Edits, Settings = settings }
                && state.ReadImagePreferences("two").Route == ImageRoute.ApiImages && state.ReadPreferences().GatewayProtocol == ChatProtocol.Messages,
                "Image route and scalar settings must round-trip per profile without affecting chat.");

            var library = state.ImageLibrary("one");
            Check((await library.ListAsync(token)).Count == 0, "A profile starts with an empty library.");
            var saved = await library.SaveAsync(vercel, OpenAI.Id, ImageRoute.ApiImages, edit);
            var batchFolder = Path.GetDirectoryName(saved[0].Path)!;
            var manifestText = await System.IO.File.ReadAllTextAsync(Path.Combine(batchFolder, "generation.json"), token);
            using var manifest = JsonDocument.Parse(manifestText);
            var root = manifest.RootElement;
            var response = root.GetProperty("response");
            var options = root.GetProperty("options");
            var outputs = root.GetProperty("outputs");
            Check(root.GetProperty("version").GetInt32() == 1 && root.GetProperty("model").GetString() == OpenAI.Id
                && root.GetProperty("createdAt").GetDateTimeOffset() == vercel.Timestamp && root.GetProperty("prompt").GetString() == edit.Prompt
                && response.GetProperty("response").GetProperty("modelId").GetString() == vercel.ModelId
                && response.GetProperty("warnings")[0].GetProperty("type").GetString() == "other"
                && response.GetProperty("usage").GetProperty("totalTokens").GetInt32() == 42
                && response.GetProperty("providerMetadata").GetProperty("fixture").GetProperty("seed").GetInt32() == 123
                && !response.TryGetProperty("images", out _) && !manifestText.Contains("fixture-secret") && !manifestText.Contains(Png),
                "A Vercel generation must preserve metadata and omit transport headers and inline image payloads.");
            Check(options.GetProperty("n").GetInt32() == 2 && options.GetProperty("providerOptions").GetProperty("openai").GetProperty("quality").GetString() == "high"
                && options.GetProperty("files")[0].GetProperty("file").GetString() == "input-1.png"
                && options.GetProperty("files")[1].GetProperty("url").GetString() == Link.Url.AbsoluteUri
                && options.GetProperty("mask").GetProperty("file").GetString() == "mask.png"
                && outputs[0].GetProperty("cost").GetDouble() == 0.01 && outputs[1].GetProperty("cost").GetDouble() == 0.04
                && System.IO.File.ReadAllBytes(saved[0].Path).SequenceEqual(File.Bytes)
                && System.IO.File.ReadAllBytes(Path.Combine(batchFolder, "input-1.png")).SequenceEqual(File.Bytes)
                && System.IO.File.ReadAllBytes(Path.Combine(batchFolder, "mask.png")).SequenceEqual(File.Bytes),
                "The manifest must locate unchanged output, reference, and mask files and retain costs and sent options.");

            var markedFiles = await library.SaveAsync(marked, OpenAI.Id, ImageRoute.Edits, markup);
            var markedFolder = Path.GetDirectoryName(markedFiles[0].Path)!;
            using var normalized = JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(Path.Combine(markedFolder, "generation.json"), token));
            var normalizedResponse = normalized.RootElement.GetProperty("response");
            Check(normalizedResponse.GetProperty("response").GetProperty("timestamp").GetDateTimeOffset() == DateTimeOffset.FromUnixTimeSeconds(1796493600)
                && normalizedResponse.GetProperty("usage").GetProperty("inputTokens").GetInt32() == 7
                && normalizedResponse.GetProperty("providerMetadata").GetProperty("openai").GetProperty("images")[0].GetProperty("revised_prompt").GetString() == "A revised prompt"
                && normalizedResponse.GetProperty("providerMetadata").GetProperty("gateway").GetProperty("cost").GetDouble() == 0.06
                && markedFiles.All(item => item.Cost == 0.03)
                && normalized.RootElement.GetProperty("options").GetProperty("providerOptions").GetProperty("openai").GetProperty("markup").GetProperty("file").GetString() == "markup.png"
                && System.IO.File.ReadAllBytes(Path.Combine(markedFolder, "markup.png")).SequenceEqual(File.Bytes),
                "Native generations must normalize metadata to Vercel style and store markup as a file.");

            // Simulate a canceled subsequent request, an interrupted staging directory, and a corrupt generation.
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            try
            {
                await Send(ImageRoute.ApiImages, OpenAI, edit, settings, 2, _ => Task.FromCanceled<HttpResponseMessage>(stopped.Token), stopped.Token);
                throw new InvalidOperationException("Expected cancellation of the subsequent image request.");
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
            Directory.CreateDirectory(Path.Combine(library.Folder, ".interrupted.tmp"));
            var corrupt = Directory.CreateDirectory(Path.Combine(library.Folder, Guid.NewGuid().ToString("N")));
            System.IO.File.WriteAllText(Path.Combine(corrupt.FullName, "generation.json"), "not-json");
            var reopened = new LocalState(directory);
            var history = await reopened.ImageLibrary("one").ListAsync(token);
            Check(history.SequenceEqual(markedFiles.Concat(saved)) && (await reopened.ImageLibrary("two").ListAsync(token)).Count == 0,
                "Completed batches survive cancellation and reopen newest first, even beside a broken manifest, and are isolated by profile.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static async Task<ImageBatch> Send(ImageRoute route, CatalogItem model, ImageDraft draft, ImageSettings settings, int count,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handle, CancellationToken token)
    {
        var calls = 0;
        using var client = new HttpClient(new FakeHandler((request, _) =>
        {
            Check(++calls == 1 && request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/prefix/" + route.Path()
                && request.Headers.Contains("X-Image-Test") && request.Headers.Accept.Any(header => header.MediaType == "application/json"), "Image route and gateway authentication.");
            return handle(request);
        }));
        var api = new StreaikApi(client, new("https://gateway.test/prefix/"), (request, access, _) =>
        {
            Check(access == new ApiAccess(ApiOperation.Image, model), "Preserve model-scoped credentials for all image routes.");
            request.Headers.Add("X-Image-Test", "fixture");
            return ValueTask.CompletedTask;
        });
        return await api.GenerateImagesAsync(route, model, draft, settings, count, token);
    }

    private static async Task<JsonElement> Json(HttpRequestMessage request)
    {
        Check(request.Content?.Headers.ContentType?.MediaType == "application/json", "Expected a JSON image request.");
        return JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
    }

    private static HttpResponseMessage VercelResponse() => Response(new
    {
        images = new[] { Png, "data:image/png;base64," + Png }, warnings = new[] { new { type = "other", message = "The image was resized." } },
        response = new { modelId = "fixture/image", timestamp = "2026-12-05T17:21:00Z", headers = new { authorization = "fixture-secret" } },
        usage = new { totalTokens = 42 },
        providerMetadata = new { gateway = new { cost = 0.08, images = new[] { new { cost = 0.01 } } }, fixture = new { seed = 123 } }
    });
    private static HttpResponseMessage NativeResponse() => Response(new
    {
        data = new[] { new { b64_json = Png, revised_prompt = "A revised prompt" }, new { b64_json = Png, revised_prompt = "Another prompt" } },
        created = 1796493600, cost = 0.06, usage = new { input_tokens = 7, output_tokens = 11, total_tokens = 18 }
    });
    private static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
