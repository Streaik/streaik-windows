using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Client;

public sealed class ConversationLibrary(LocalState state, string profile, ContentClient? central = null, CancellationToken lifetime = default)
{
    private sealed class Revision(string? tag = null, bool exists = false)
    {
        public readonly SemaphoreSlim Writes = new(1);
        public string? Tag = tag;
        public bool Exists = exists;
    }

    private readonly ConditionalWeakTable<Conversation, Revision> _revisions = new();
    public bool IsCentral => central is not null;

    // Both clients claim before dispatch. A manual follow-up never moves this cursor.
    public async Task UpdateScheduleAsync(Conversation chat, long? occurrence, CancellationToken token)
    {
        lifetime.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        var rule = ConversationSchedule.Parse(chat.Schedule) ?? throw new IOException("Invalid schedule.");
        if (occurrence is { } due && (due <= chat.ScheduleLast || rule.Occurrence(chat.ScheduleLast,
                DateTimeOffset.FromUnixTimeMilliseconds(due)) != due)) throw new IOException("Occurrence already claimed.");
        var original = chat.Metadata;
        var expected = central is null ? PortableConversations.Write(chat) : null;
        chat.Metadata = new(original!);
        if (occurrence is null || rule.Frequency == ScheduleFrequency.Once) chat.ClearSchedule();
        else chat.ScheduleLast = occurrence;
        try
        {
            if (central is null) state.SaveConversation(profile, chat, expected);
            else await SaveAsync(chat, token);
        }
        catch { chat.Metadata = original; throw; }
    }

    public async Task<IReadOnlyList<Conversation>> ListAsync(CancellationToken token)
    {
        if (central is null) return state.History(profile);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var records = await central.ListAsync(ContentCollection.Conversations, Decode, request.Token).ConfigureAwait(false);
        return records.OrderByDescending(chat => chat.Pinned).ThenByDescending(chat => chat.Updated).ToArray();
    }

    public static bool Matches(Conversation chat, string query) => string.IsNullOrWhiteSpace(query)
        || chat.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
        || chat.Messages.Any(m => m.Role != Role.system && PortableConversations.Text(m).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));

    public async Task<Conversation?> FindAsync(string id, CancellationToken token)
    {
        if (central is null) return state.Find(profile, id);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        return await central.FindAsync(ContentCollection.Conversations, id, request.Token).ConfigureAwait(false) is { } record ? Decode(record) : null;
    }

    public async Task SaveAsync(Conversation chat, CancellationToken token)
    {
        if (central is null) { state.Save(profile, chat); return; }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        var revision = _revisions.GetValue(chat, _ => new());
        var body = PortableConversations.Write(new Conversation { Id = chat.Id, Metadata = chat.Metadata, Extra = chat.Extra,
            Messages = chat.Messages.Select(MemoryTools.WithoutActivity).ToList() });
        await revision.Writes.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            revision.Tag = await central.SaveAsync(ContentCollection.Conversations, chat.Id, body,
                revision.Exists ? revision.Tag ?? throw ContentClient.MissingRevision() : null, request.Token).ConfigureAwait(false);
            revision.Exists = true;
        }
        finally { revision.Writes.Release(); }
    }

    public async Task DeleteAsync(Conversation chat, CancellationToken token)
    {
        if (central is null) { state.Delete(profile, chat.Id); return; }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
        if (!_revisions.TryGetValue(chat, out var revision)) throw ContentClient.MissingRevision();
        await revision.Writes.WaitAsync(request.Token).ConfigureAwait(false);
        try { await central.DeleteAsync(ContentCollection.Conversations, chat.Id, revision.Tag, request.Token).ConfigureAwait(false); }
        finally { revision.Writes.Release(); }
    }

    public bool SameRevision(Conversation first, Conversation second) => !IsCentral ||
        _revisions.TryGetValue(first, out var a) && _revisions.TryGetValue(second, out var b) && a.Tag is not null && a.Tag == b.Tag;

    private Conversation Decode(ContentRecord record)
    {
        try
        {
            var chat = PortableConversations.Read(record.Document, allowEmpty: true);
            // A record from a different client cannot attest to execution on this machine.
            foreach (var message in chat.Messages) LocalToolWire.MarkRemote(message);
            _revisions.Add(chat, new(record.Revision, true));
            return chat;
        }
        catch (JsonException error) { throw ContentClient.InvalidDocument(error); }
    }
}
