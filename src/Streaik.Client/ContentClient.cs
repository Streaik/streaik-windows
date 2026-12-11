using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Streaik.Client;

public sealed class ContentStorageFailure(string message, Exception? inner = null) : IOException(message, inner);

public enum ContentCollection { Conversations, Images, Speech, Transcriptions, Videos }

public sealed record ContentRecord(JsonElement Document, string? Revision);

/// <summary>Client for the same Content API used by Streaik Web. Revisions belong to individual reads.</summary>
public sealed class ContentClient(HttpClient http, Uri baseUrl, Func<CancellationToken, Task<string>> bearer)
{
    public Uri BaseUrl { get; } = new(baseUrl.AbsoluteUri.TrimEnd('/') + "/");
    private sealed record Summary(string Id);
    private sealed record Page(Summary[] Items, string? NextCursor);

    public Task<IReadOnlyList<ContentRecord>> ListAsync(ContentCollection collection, CancellationToken token) =>
        ListAsync(collection, static item => item, token);

    internal async Task<IReadOnlyList<T>> ListAsync<T>(ContentCollection collection, Func<ContentRecord, T> decode, CancellationToken token)
    {
        var records = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var idle = 0;
        string? cursor = null;
        do
        {
            var url = Collection(collection);
            if (cursor is not null) url += "?cursor=" + Uri.EscapeDataString(cursor);
            var page = await WithDeadlineAsync(token, async cancellation =>
            {
                using var response = await SendAsync(HttpMethod.Get, url, cancellation).ConfigureAwait(false);
                RequireSuccess(response);
                return await ReadAsync<Page>(response, cancellation).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (page.Items is null || page.Items.Any(item => item?.Id is null)) throw InvalidDocument();
            var ids = page.Items.Select(item => item.Id).Where(seen.Add).ToArray();
            idle = ids.Length == 0 ? idle + 1 : 0;
            cursor = string.IsNullOrEmpty(page.NextCursor) ? null : page.NextCursor;
            if (cursor is not null && (!cursors.Add(cursor) || idle >= 10))
                throw new ContentStorageFailure("Central storage pagination did not advance.");
            foreach (var batch in ids.Chunk(4))
            {
                var details = await Task.WhenAll(batch.Select(id => FindAsync(collection, id, token))).ConfigureAwait(false);
                foreach (var detail in details.OfType<ContentRecord>())
                {
                    token.ThrowIfCancellationRequested();
                    records.Add(decode(detail));
                }
            }
        } while (cursor is not null);
        return records;
    }

    public Task<ContentRecord?> FindAsync(ContentCollection collection, string id, CancellationToken token) => WithDeadlineAsync<ContentRecord?>(token, async cancellation =>
    {
        using var response = await SendAsync(HttpMethod.Get, RecordPath(collection, id), cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        RequireSuccess(response);
        var doc = await ReadAsync<JsonElement>(response, cancellation).ConfigureAwait(false);
        if (PortableConversations.String(doc, "id") != id) throw InvalidDocument();
        return new(doc, response.Headers.ETag?.ToString());
    });

    public Task<string> SaveAsync(ContentCollection collection, string id, string json, string? revision, CancellationToken token) => WithDeadlineAsync(token, async cancellation =>
    {
        var path = RecordPath(collection, id);
        using var response = await SendAsync(revision is null ? HttpMethod.Post : HttpMethod.Put,
            revision is null ? Collection(collection) : path, cancellation, json, revision).ConfigureAwait(false);
        RequireSuccess(response);
        return response.Headers.ETag is { IsWeak: false } tag && tag != EntityTagHeaderValue.Any ? tag.ToString()
            : throw MissingRevision();
    });

    public Task DeleteAsync(ContentCollection collection, string id, string? revision, CancellationToken token) => WithDeadlineAsync(token, async cancellation =>
    {
        using var response = await SendAsync(HttpMethod.Delete, RecordPath(collection, id), cancellation,
            revision: revision ?? throw MissingRevision()).ConfigureAwait(false);
        RequireSuccess(response);
        return true;
    });

    private static async Task<T> WithDeadlineAsync<T>(CancellationToken token, Func<CancellationToken, Task<T>> action)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await action(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new ContentStorageFailure("The Central storage request timed out.", error); }
    }

    internal static ContentStorageFailure MissingRevision() => new("Central storage did not provide a record revision. Reload before trying again.");
    internal static ContentStorageFailure InvalidDocument(Exception? inner = null) => new("Central storage returned an invalid document.", inner);

    private static string Collection(ContentCollection collection) => "v1/" + collection.ToString().ToLowerInvariant();

    private static string RecordPath(ContentCollection collection, string id)
    {
        if (id.Length is < 1 or > 160 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            || collection == ContentCollection.Conversations && id.Equals("search", StringComparison.OrdinalIgnoreCase))
            throw new ContentStorageFailure("Invalid Central storage record ID.");
        return Collection(collection) + "/" + id;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken token, string? body = null, string? revision = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUrl, path));
        request.Headers.CacheControl = new() { NoStore = true };
        if (revision is not null)
        {
            if (!EntityTagHeaderValue.TryParse(revision, out var tag) || tag.IsWeak || tag == EntityTagHeaderValue.Any) throw MissingRevision();
            request.Headers.IfMatch.Add(tag);
        }
        request.Headers.Authorization = new("Bearer", await bearer(token).ConfigureAwait(false));
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); }
        catch (HttpRequestException error) { throw new ContentStorageFailure("Could not connect to Central storage.", error); }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken token)
    {
        try { return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token).ConfigureAwait(false) ?? throw InvalidDocument(); }
        catch (JsonException error) { throw InvalidDocument(error); }
        catch (HttpRequestException error) { throw new ContentStorageFailure("Could not read from Central storage.", error); }
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new ContentStorageFailure((int)response.StatusCode switch
        {
            401 or 403 => "Central storage access was denied. Check permissions and sign in again.",
            404 or 409 or 412 => "This Central record has changed. Reload before trying again.",
            413 => "This record is too large to save to Central storage.",
            var status => $"Central storage returned HTTP {status}."
        });
    }
}
