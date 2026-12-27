using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Streaik.Client;

public sealed record SpeechClip(Guid Id, string Title, string Model, DateTimeOffset Timestamp, string MediaType, string? Format)
{
    private const int PreviewLimit = 2048;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextPreview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? GatewayCost { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? SpeechResponse { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int OriginalAudioOffset { get; init; }
    [JsonIgnore] public string DisplayText => Text ?? TextPreview ?? Title;
    [JsonIgnore] public decimal? DisplayGatewayCost => GatewayCost is >= 0 ? GatewayCost
        : GatewayAudioCost.Read(PortableConversations.Value(SpeechResponse ?? default, "providerMetadata"));

    [JsonIgnore] public string Extension => MediaType switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3", "audio/wav" or "audio/wave" or "audio/x-wav" => ".wav",
        "audio/ogg" or "audio/opus" => ".ogg", "audio/aac" => ".aac", "audio/flac" or "audio/x-flac" => ".flac",
        "audio/mp4" or "audio/x-m4a" => ".m4a", "audio/webm" => ".webm", "application/zip" => ".zip",
        "audio/pcm" or "audio/l16" => ".pcm", "audio/basic" => ".au",
        _ when Format is "pcm" or "pcm16" or "pcm_s16le" => ".pcm",
        _ => ".bin"
    };

    [JsonIgnore] public bool CanPlay => Extension is ".mp3" or ".wav" or ".ogg" or ".aac" or ".flac" or ".m4a" or ".webm";
    public static SpeechClip Create(string text, string model, SpeechAudio audio)
    {
        var preview = new StringBuilder();
        foreach (var rune in text.AsSpan().Trim().EnumerateRunes())
        {
            if (preview.Length + rune.Utf16SequenceLength > PreviewLimit)
            {
                preview.Append('…');
                break;
            }
            preview.Append(rune.ToString());
        }
        var value = preview.ToString();
        var title = string.Concat(string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).EnumerateRunes().Take(72).Select(r => r.ToString()));
        var fullText = text.Trim();
        return new(Guid.NewGuid(), title, model, audio.Timestamp, audio.MediaType, audio.Format)
        { TextPreview = value, Text = fullText == value ? null : fullText, GatewayCost = audio.GatewayCost,
            SpeechResponse = audio.SpeechResponse, OriginalAudioOffset = audio.OriginalAudioOffset };
    }

    internal JsonObject Result() => SpeechResponse?.Deserialize<JsonObject>() ?? new JsonObject
    {
        ["audio"] = new JsonObject { ["mediaType"] = MediaType, ["format"] = Format },
        ["warnings"] = new JsonArray(), ["response"] = new JsonObject { ["modelId"] = Model, ["timestamp"] = Timestamp },
        ["providerMetadata"] = GatewayCost is { } cost ? new JsonObject { ["gateway"] = new JsonObject { ["cost"] = cost } } : null
    };

    internal JsonObject CompleteResult(byte[] bytes)
    {
        var result = Result();
        if (result["audio"] is JsonObject audio && audio["base64"] is null)
        {
            var raw = bytes.AsSpan();
            if (OriginalAudioOffset == 44 && raw.Length > 44) raw = raw[44..];
            else if (OriginalAudioOffset == 58 && raw.Length > 58 && raw[50..54].SequenceEqual("data"u8)
                && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw[54..58]) is > 0 and var size && size <= raw.Length - 58)
                raw = raw.Slice(58, size);
            audio["base64"] = Convert.ToBase64String(raw);
        }
        return result;
    }
}

public interface ISpeechLibrary
{
    Task<IReadOnlyList<SpeechClip>> ListAsync(CancellationToken token);
    Task SaveAsync(SpeechClip clip, byte[] audio, CancellationToken token);
    string AudioPath(SpeechClip clip);
    Task RemoveAsync(SpeechClip clip, CancellationToken token);
}

public sealed class SpeechLibrary(string directory) : ISpeechLibrary
{
    // The source text may need six JSON bytes per input byte when escaped.
    private const int ManifestLimit = 6 * SpeechRoutes.MaxTextBytes + 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string Folder(Guid id) => Path.Combine(directory, id.ToString("N"));
    public string AudioPath(SpeechClip clip) => Path.Combine(Folder(clip.Id), "audio" + clip.Extension);

    public async Task<IReadOnlyList<SpeechClip>> ListAsync(CancellationToken token)
    {
        if (!Directory.Exists(directory)) return [];
        var clips = new List<SpeechClip>();
        foreach (var folder in Directory.EnumerateDirectories(directory))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id)) continue;
            try
            {
                await using var manifest = new FileStream(Path.Combine(folder, "clip.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true);
                if (manifest.Length is <= 0 or > ManifestLimit) continue;
                var clip = await JsonSerializer.DeserializeAsync<SpeechClip>(manifest, Json, token).ConfigureAwait(false);
                if (clip is not { Title.Length: > 0, Model.Length: > 0, MediaType.Length: > 0 } || clip.Id != id) continue;
                var file = new FileInfo(AudioPath(clip));
                if (file.Exists && file.Length is > 0 and <= SpeechRoutes.MaxAudioBytes + 44) clips.Add(clip);
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { /* Skip unreadable entries. */ }
        }
        return clips.OrderByDescending(clip => clip.Timestamp).ToArray();
    }

    public async Task SaveAsync(SpeechClip clip, byte[] audio, CancellationToken token)
    {
        if (audio.Length is <= 0 or > SpeechRoutes.MaxAudioBytes + 44) throw new IOException("Invalid speech audio size.");
        token.ThrowIfCancellationRequested();
        var temporary = Path.Combine(directory, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(temporary, "audio" + clip.Extension), audio, token).ConfigureAwait(false);
            var result = clip.Result();
            // The neighboring audio file supplies the bytes; the manifest retains the Vercel fields.
            (result["audio"] as JsonObject)?.Remove("base64");
            var saved = clip with { SpeechResponse = JsonSerializer.SerializeToElement(result) };
            await File.WriteAllTextAsync(Path.Combine(temporary, "clip.json"), JsonSerializer.Serialize(saved, Json), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(temporary, Folder(clip.Id));
        }
        finally
        {
            try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* A pending folder is never listed. */ }
        }
    }

    public void Remove(Guid id)
    {
        var path = Folder(id);
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }

    Task ISpeechLibrary.RemoveAsync(SpeechClip clip, CancellationToken token) { Remove(clip.Id); return Task.CompletedTask; }
}
