using System;
using System.Threading;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia.Controls;

namespace AgoraDesktop;

// A sync page may be rebuilt as pairing progresses. Only the filter follows
// such a rebuild. Controls, library observers and refresh callbacks do not.
internal sealed class PeerSettingsPresentation : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly DesktopSettingsPage page;
    private readonly Func<NewChatPolicy> readPolicy;
    public ISettingsSurface Surface { get; }
    public PeerSettingsActions Actions { get; }
    public bool Current => !Actions.Closing && !lifetime.IsCancellationRequested && Surface.IsCurrent(page);
    internal NewChatPolicy Policy => readPolicy();
    public string? Pair => Policy.Pair;

    // Once accepted, a grant may finish during shutdown. Never apply it to a
    // replacement page or a different pairing, even with the same category.
    public bool HasPair(string? pair) => !lifetime.IsCancellationRequested && Pair == pair;
    public Task<string?> ShowDialogAsync(MaterialPageDialog dialog, Control focus) =>
        Actions.ShowAsync(dialog, () => Surface.ShowAsync(dialog, focus));
    public string Filter { get; set; }
    public string? SharedOnlyPair { get; set; }
    public (bool Paired, bool Enabled, string? Invitation, string? Comparison)? Stage { get; set; }
    public TextBlock? Status { get; set; }
    public Action? RefreshChats { get; set; }
    public Action? RefreshLabels { get; set; }

    public PeerSettingsPresentation(PeerSettingsPresentation? previous, DesktopSettingsPage page,
        ISettingsSurface surface, PeerSettingsActions actions, Func<NewChatPolicy> readPolicy)
    {
        this.page = page;
        this.readPolicy = readPolicy;
        Surface = surface;
        Actions = actions;
        Filter = previous?.Filter ?? "";
        SharedOnlyPair = previous?.SharedOnlyPair;
    }

    public void ObserveLibrary(Control row, Func<bool> current, Func<Task> refresh)
    {
        var token = lifetime.Token;
        int subscription = 0;
        row.Unloaded += (_, _) => subscription++;
        row.Loaded += async (_, _) =>
        {
            int active = ++subscription;
            try
            {
                while (!token.IsCancellationRequested && active == subscription && current())
                {
                    await refresh();
                    await Task.Delay(3000, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        };
    }

    public void Dispose()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
        lifetime.Dispose();
        RefreshChats = null;
        RefreshLabels = null;
        Status = null;
        Stage = null;
    }
}
