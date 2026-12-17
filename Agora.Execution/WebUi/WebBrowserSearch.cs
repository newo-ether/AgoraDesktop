using System.Text.Json;
using System.Threading.Channels;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class WebBrowserSession
{
    // Searches use independent latest-only queues. Only the socket actor publishes results.
    private readonly SearchSlot globalSearch = new();
    private readonly SearchSlot localSearch = new();
    private readonly record struct Inbox(JsonElement Command, SearchResult? Result = null);
    private sealed record SearchRequest(string Query, string? Chat, long Sequence, long Revision, CancellationToken Cancel);
    private sealed record SearchResult(SearchSlot Slot, SearchRequest Request, List<object> Hits, bool Failed);

    private sealed class SearchSlot
    {
        public readonly Channel<SearchRequest> Pending = Channel.CreateBounded<SearchRequest>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        private long revision = -1;
        private CancellationTokenSource? stop;

        public void Reset()
        {
            stop?.Cancel();
            stop?.Dispose();
            stop = null;
            revision = -1;
        }

        public void Schedule(JsonElement command, string? chat, long sequence, CancellationToken token)
        {
            long next = Number(command, "revision");
            if (next <= revision) return;
            Reset();
            revision = next;
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Pending.Writer.TryWrite(new(Text(command, "text") ?? "", chat, sequence, next, stop.Token));
        }
    }

    private async Task RunSearchAsync(SearchSlot slot)
    {
        try
        {
            await foreach (var request in slot.Pending.Reader.ReadAllAsync(token))
            {
                if (request.Cancel.IsCancellationRequested) continue;
                SearchResult result;
                try
                {
                    var hits = await Task.Run(() => Search(runtime.Store, request.Query, request.Chat, request.Cancel),
                        request.Cancel).ConfigureAwait(false);
                    result = new(slot, request, hits, false);
                }
                catch (Exception) when (request.Cancel.IsCancellationRequested) { continue; }
                catch (Exception) { result = new(slot, request, [], true); }
                await commands.Writer.WriteAsync(new(default, result), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }

    private Task PublishSearchAsync(SearchResult result)
    {
        var request = result.Request;
        if (request.Cancel.IsCancellationRequested) return Task.CompletedTask;
        if (result.Slot == localSearch)
        {
            if (request.Sequence != seq || request.Chat != conversationId) return Task.CompletedTask;
            return EmitAsync(new { type = "conversation_search", connectionId = Id, conversationId, seq,
                request.Revision, request.Query, searching = false, result.Failed, matches = result.Hits });
        }
        return EmitAsync(new { type = "search", connectionId = Id, request.Revision, request.Query,
            searching = false, result.Failed, items = result.Hits });
    }

    internal static List<object> Search(SqliteConversationStore store, string query, string? chat, CancellationToken token)
    {
        List<object> results = [];
        if (query.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(query)) return results;
        string? id = null;
        string title = "";
        List<object> snippets = [];
        void FinishChat()
        {
            if (chat == null && id != null && (snippets.Count > 0 || title.Contains(query, StringComparison.OrdinalIgnoreCase)))
                results.Add(new { id, title, score = snippets.Count, snippets });
        }
        foreach (var row in store.ReadSelectedText(chat, token))
        {
            token.ThrowIfCancellationRequested();
            if (row.MessageId == null)
            {
                FinishChat();
                if (results.Count >= 100) return results;
                id = row.ChatId;
                title = row.Title;
                snippets = [];
                continue;
            }
            if (snippets.Count >= 2) continue;
            int cursor = 0, occurrence = 0;
            while (row.Text.IndexOf(query, cursor, StringComparison.OrdinalIgnoreCase) is >= 0 and var start)
            {
                token.ThrowIfCancellationRequested();
                int endExclusive = start + query.Length;
                if (chat == null)
                {
                    snippets.Add(new { text = row.Text[Math.Max(0, start - 20)..Math.Min(row.Text.Length, endExclusive + 20)] });
                    break;
                }
                results.Add(new { row.MessageId, start, endExclusive, occurrence, key = row.MessageId + ":" + occurrence++ });
                cursor = endExclusive;
                if (results.Count >= 10000) return results;
            }
        }
        FinishChat();
        return results;
    }
}
