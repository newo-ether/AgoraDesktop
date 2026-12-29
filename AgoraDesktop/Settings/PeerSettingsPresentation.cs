using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace AgoraDesktop;

// A sync page may be rebuilt as pairing progresses. Only the filter follows
// such a rebuild. Controls, library observers and refresh callbacks do not.
internal sealed class PeerSettingsPresentation : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    public string Filter { get; set; }
    public string? SharedOnlyPair { get; set; }
    public (bool Paired, bool Enabled, string? Invitation, string? Comparison)? Stage { get; set; }
    public TextBlock? Status { get; set; }
    public Action? RefreshChats { get; set; }
    public Action? RefreshLabels { get; set; }

    public PeerSettingsPresentation(PeerSettingsPresentation? previous)
    {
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
