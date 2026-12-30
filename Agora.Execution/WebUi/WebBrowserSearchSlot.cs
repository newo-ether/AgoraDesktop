using System.Text.Json;
using System.Threading.Channels;
using Agora.Storage;
using static Agora.Execution.WebBrowserJson;

namespace Agora.Execution;

internal sealed record WebBrowserSearchRequest(string Query, string? Chat, long Sequence, long Revision, CancellationToken Cancel);
internal sealed record WebBrowserSearchResult(WebBrowserSearchSlot Slot, WebBrowserSearchRequest Request, List<object> Hits, bool Failed);

internal sealed class WebBrowserSearchSlot
{
    private readonly Channel<WebBrowserSearchRequest> pending = Channel.CreateBounded<WebBrowserSearchRequest>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private long revision = -1;
    private CancellationTokenSource? stop;

    internal void Reset()
    {
        stop?.Cancel();
        stop?.Dispose();
        stop = null;
        revision = -1;
    }

    // Android WebUiSync.kt: only a newer revision is admitted. A blank query answers at once,
    // so no scan is scheduled and whatever was still running is cancelled here.
    internal bool Accept(JsonElement command, string? chat, long sequence, CancellationToken token)
    {
        long next = Number(command, "revision");
        if (next <= revision) return false;
        Reset();
        revision = next;
        string query = Text(command, "text") ?? "";
        if (string.IsNullOrWhiteSpace(query)) return true;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        pending.Writer.TryWrite(new(query, chat, sequence, next, stop.Token));
        return true;
    }

    internal async Task RunAsync(Func<string?, CancellationToken, IEnumerable<SelectedTextRow>> readSelectedText,
         Func<WebBrowserSearchResult, ValueTask> post, CancellationToken token)
    {
        try
        {
            await foreach (var request in pending.Reader.ReadAllAsync(token))
            {
                if (request.Cancel.IsCancellationRequested) continue;
                WebBrowserSearchResult result;
                try
                {
                    var hits = await Task.Run(() => WebBrowserSearch.Search(
                        readSelectedText(request.Chat, request.Cancel), request.Query, request.Chat, request.Cancel),
                        request.Cancel).ConfigureAwait(false);
                    result = new(this, request, hits, false);
                }
                catch (Exception) when (request.Cancel.IsCancellationRequested) { continue; }
                catch (Exception) { result = new(this, request, [], true); }
                await post(result);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }
}
