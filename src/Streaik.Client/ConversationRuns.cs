using Streaik.Vercel.Models;

namespace Streaik.Client;

// One registry per open client session. Mutations run on the owning context,
// just like the async stream consumers. Storage remains the source of idle chats.
public sealed class ConversationRuns
{
    private readonly Dictionary<string, ConversationRun> _active = new(StringComparer.Ordinal);
    public IEnumerable<ConversationRun> Active => _active.Values;
    public ConversationRun? Find(string id) => _active.GetValueOrDefault(id);

    public ConversationRun? Start(Conversation conversation, CancellationToken lifetime)
    {
        if (_active.ContainsKey(conversation.Id)) return null;
        var run = new ConversationRun(conversation, lifetime);
        _active.Add(conversation.Id, run);
        return run;
    }

    public void Finish(ConversationRun run)
    {
        if (Find(run.Conversation.Id) != run) return;
        _active.Remove(run.Conversation.Id);
        run.Cancellation.Dispose();
    }
}

public sealed class ConversationRun
{
    internal ConversationRun(Conversation conversation, CancellationToken lifetime)
    {
        Conversation = conversation;
        Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    }

    public Conversation Conversation { get; }
    public CancellationTokenSource Cancellation { get; }
    public int ReplyStart { get; private set; }
    public ReplyAccumulator? Reply
    {
        get;
        set
        {
            if (value is not null && field is null) ReplyStart = Conversation.Messages.Count;
            field = value;
        }
    }

    // Only the current request is unsaved. Never append its snapshot to replay history.
    public IReadOnlyList<UIMessage> ReplyRounds(UIMessage? live = null)
    {
        var rounds = Conversation.Messages[ReplyStart..];
        if (live is not null) rounds.Add(live);
        return rounds;
    }

    public CatalogItem? Answer { get; set; }
    public ChatMcpTurn? Mcp { get; set; }
    public RequestContext? Context { get; set; }
    public string? Progress { get; set; }
    public string? Notice { get; set; }
    public Func<CancellationToken, Task<bool?>>? StopProvider { get; set; }
    public bool Stopping { get; set; }
    public bool WaitingForInput => _waiting > 0;
    public event Action? InputChanged;

    private int _waiting;
    private readonly SemaphoreSlim _dialog = new(1, 1);
    private TaskCompletionSource _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Attach(bool visible)
    {
        if (visible) _attached.TrySetResult();
        else if (_attached.Task.IsCompleted) _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Keep requests in the native tool loop. A navigation is neither a denial
    // nor permission to open a dialog over another conversation.
    public async Task<T> RequestInputAsync<T>(Func<CancellationToken, Task<T>> present, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token, token);
        var ct = linked.Token;
        await _dialog.WaitAsync(ct);
        try
        {
            _waiting++;
            InputChanged?.Invoke();
            while (!_attached.Task.IsCompleted) await _attached.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return await present(ct);
        }
        finally
        {
            _waiting--;
            _dialog.Release();
            InputChanged?.Invoke();
        }
    }
}
