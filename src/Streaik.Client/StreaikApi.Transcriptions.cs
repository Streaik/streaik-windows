using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Client;

public sealed partial class StreaikApi
{
    public async Task<Transcript> TranscribeAsync(CatalogItem model, string fileName, ReadOnlyMemory<byte> audio,
        TranscriptionSettings settings, CancellationToken token, IProgress<string>? preview = null, string? contentType = null)
    {
        token.ThrowIfCancellationRequested();
        settings = settings.Normalized();
        var route = settings.Route;
        if (!route.SupportsFile(model) || ChatDecisions.QualifiedProvider(model.Id) is not { } provider)
            throw new ClientFailure("Choose a transcription model supported by this route.");
        if (audio.IsEmpty || TranscriptionAudioFiles.MediaType(fileName, contentType) is not { } mediaType)
            throw new ClientFailure("Choose a supported, nonempty audio file.");
        if (audio.Length > route.UploadLimit()) throw new ClientFailure("This audio file exceeds the upload limit.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var options = provider switch
        {
            "openai" => settings.OpenAI.Options(route, model.Id),
            "breadtts" => (settings.BreadTTS with { Language = null, Prompt = null, Temperature = null }).Options(route, model.Id),
            "voicemaker" when settings.VoiceMakerLanguage is { Length: > 0 } language => new JsonObject { ["language"] = language },
            _ => new JsonObject()
        };
        if (provider == "khayaai")
        {
            if (model.Id == "khayaai/speech-recognition" && settings.KhayaLanguage?.Trim() is { Length: > 0 and <= 35 } language)
                options["language"] = language;
            if (settings.KhayaTimestamps is "word" or "segment") options["timestamps"] = settings.KhayaTimestamps;
        }
        else if (provider == "navana")
        {
            if (settings.NavanaDiagnostics is { } aux) options["aux"] = aux;
            if (settings.NavanaParseNumber is { } parse) options["parse_number"] = parse;
        }
        if (settings.ByProvider?.GetValueOrDefault(provider) is { } configuration)
            foreach (var (name, value) in configuration)
                if (!new[] { "model", "file", "audio" }.Contains(name, StringComparer.OrdinalIgnoreCase)) options[name] = value?.DeepClone();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, route.Path()));
        string? format = null;
        if (route == TranscriptionRoute.AudioTranscriptions)
        {
            format = (string?)options["response_format"] ?? (provider == "aquavoice" && options["diarize"]?.GetValue<bool>() == true
                ? "diarized_json" : provider is "aiand" or "cohere" or "khayaai" or "navana" or "soynade" ? "json" : "verbose_json");
            if (provider is not ("openai" or "cohere")) options["response_format"] = format;
            var form = new MultipartFormDataContent();
            request.Content = form;
            form.Add(new StringContent(model.Id), "model");
            var file = new ReadOnlyMemoryContent(audio);
            file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            form.Add(file, "file", Path.GetFileName(fileName));
            foreach (var (name, value) in options)
            {
                if (value is JsonArray values)
                    foreach (var item in values) AddField(name, item);
                else AddField(name, value);
            }
            request.Headers.Accept.ParseAdd(format switch { "text" or "srt" => "text/plain", "vtt" => "text/vtt", _ => "application/json" });

            void AddField(string name, JsonNode? value)
            {
                if (value is not null) form.Add(new StringContent(value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString()), name);
            }
        }
        else
        {
            var streaming = route == TranscriptionRoute.ApiStream;
            var body = new JsonObject { ["model"] = model.Id, ["audio"] = Convert.ToBase64String(audio.Span) };
            if (streaming) body["inputAudioFormat"] = new JsonObject { ["type"] = mediaType };
            else
            {
                body["mediaType"] = mediaType;
                if (settings.TimestampGranularities.Length > 0) body["timestampGranularities"] = JsonSerializer.SerializeToNode(settings.TimestampGranularities);
            }
            if (options.Count > 0) body["providerOptions"] = new JsonObject { [provider] = options };
            request.Content = JsonContent.Create(body);
            request.Headers.Accept.ParseAdd(streaming ? "text/event-stream" : "application/json");
        }
        request.Headers.CacheControl = new() { NoStore = true };
        try
        {
            using var response = await SendAsync(request, new(ApiOperation.Transcription, model, provider), deadline.Token).ConfigureAwait(false);
            return await TranscriptionWire.ReadAsync(response, route, format, preview, deadline.Token, model.Id).ConfigureAwait(false);
        }
        catch (JsonException) { throw new ClientFailure("The gateway returned an unreadable transcript."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new ClientFailure("Transcription timed out."); }
    }
}
