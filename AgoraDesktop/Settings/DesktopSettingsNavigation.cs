using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace AgoraDesktop;

public sealed class DesktopSettingsNavigation : Panel
{
    private readonly Dictionary<string, double> positions = new(StringComparer.Ordinal);
    private DesktopSettingsPage? target;
    private readonly MaterialPageFade fade;
    private Action? completed;
    public bool IsTransitioning => fade.IsRunning;
    internal bool IsClosing { get; private set; }
    internal bool IsCurrent(DesktopSettingsPage page) => ReferenceEquals(target, page);

    public DesktopSettingsNavigation()
    {
        Name = "SettingsNavigation"; ClipToBounds = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);
        fade = new MaterialPageFade(this);
        DetachedFromVisualTree += (_, _) => Cancel();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            target?.Back.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            e.Handled = true;
        };
    }

    public void Navigate(DesktopSettingsPage page, Action? completed = null)
    {
        if (IsClosing || ReferenceEquals(target, page)) return;
        if (target?.ScrollKey is { } key) positions[key] = target.Viewport.Offset.Y;
        Cancel();
        var outgoing = target;
        target = page;
        this.completed = completed;
        page.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(page, KeyboardNavigationMode.Continue);
        Children.Add(page);
        if (page.ScrollKey is { } path && positions.TryGetValue(path, out var y) && y > 0)
        {
            // Wait for the first populated layout (instruction files load asynchronously).
            void Restore(object? sender, EventArgs args)
            {
                if (ReferenceEquals(target, page) && page.Body.Children.Count == 0) return;
                page.LayoutUpdated -= Restore;
                if (ReferenceEquals(target, page)) page.Viewport.Offset = new Vector(0, Math.Min(y, Math.Max(0, page.Viewport.Extent.Height - page.Viewport.Viewport.Height)));
            }
            page.LayoutUpdated += Restore;
        }
        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(target, page) && page.Back.IsVisible) page.Back.Focus(); }, DispatcherPriority.Loaded);
        if (outgoing is null)
        {
            // Opening the shell already fades it in.
            Complete();
            return;
        }
        fade.Start(outgoing, page, () =>
        {
            Children.Remove(outgoing);
            Complete();
        });
    }

    private void Complete()
    {
        var action = completed;
        completed = null;
        action?.Invoke();
    }

    public void Cancel()
    {
        completed = null;
        fade.Finish();
    }

    internal void Close()
    {
        IsClosing = true;
        target = null;
        Cancel();
    }
}
