using System.Text.Json;

namespace Streaik.Client;

public sealed record CompletedTranscription(Guid Id, string Model, string SourceName, DateTimeOffset Timestamp, Transcript Transcript)
{
    internal CompletedTranscription WithResult() => Transcript.TranscriptionResponse is not null ? this :
        this with { Transcript = Transcript with { TranscriptionResponse = TranscriptionWire.Result(Transcript, Model, Timestamp) } };
}

public interface ITranscriptionLibrary
{
    Task<IReadOnlyList<CompletedTranscription>> ListAsync(CancellationToken token);
    Task SaveAsync(CompletedTranscription entry, CancellationToken token);
    Task DeleteAsync(CompletedTranscription entry, CancellationToken token);
}

public sealed class TranscriptionLibrary(string directory) : ITranscriptionLibrary
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<CompletedTranscription>> ListAsync(CancellationToken token)
    {
        var entries = new List<CompletedTranscription>();
        if (!Directory.Exists(directory)) return entries;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            try
            {
                await using var stream = File.OpenRead(path);
                if (await JsonSerializer.DeserializeAsync<CompletedTranscription>(stream, Json, token).ConfigureAwait(false)
                    is { Model.Length: > 0, SourceName: not null, Transcript: { Text: not null, Segments: not null } } entry && entry.Id == id)
                    entries.Add(entry);
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { /* Skip unreadable entries. */ }
        }
        return entries.OrderByDescending(entry => entry.Timestamp).ToArray();
    }

    public async Task SaveAsync(CompletedTranscription entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await JsonSerializer.SerializeAsync(stream, entry.WithResult(), Json, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, EntryPath(entry.Id), overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* An unfinished file is never listed. */ }
        }
    }

    public void Delete(Guid id) => File.Delete(EntryPath(id));
    Task ITranscriptionLibrary.DeleteAsync(CompletedTranscription entry, CancellationToken token) { Delete(entry.Id); return Task.CompletedTask; }
    private string EntryPath(Guid id) => Path.Combine(directory, $"{id:N}.json");
}
