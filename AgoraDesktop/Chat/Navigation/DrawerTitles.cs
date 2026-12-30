using System;
using System.Threading;
using System.Threading.Tasks;

namespace AgoraDesktop;

internal sealed class DrawerTitles(
    Func<string, CancellationToken, bool, Task<bool>> generate, Func<bool> notifications,
    Action<string> notice, Func<bool> automaticEnabled) : IDisposable
{
    private readonly CancellationTokenSource titles = new();
    private bool disposed;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        titles.Cancel();
        titles.Dispose();
    }

    internal void FirstReplyCompleted(string id)
    {
        if (automaticEnabled()) _ = GenerateTitleAsync(id, automatic: true);
    }

    internal async Task GenerateTitleAsync(string id, bool automatic = false)
    {
        if (disposed) return;
        try
        {
            if (notifications()) notice(UiText.Get("Generating title…"));
            bool applied = await generate(id, titles.Token, automatic);
            if (!disposed && notifications()) notice(applied ? UiText.Get("Title generated") : UiText.Get("The conversation was renamed or deleted."));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!disposed && (!automatic || notifications())) notice(UiText.Detail(UiText.Get("Could not generate title"), error.GetType().Name)); }
    }
}
