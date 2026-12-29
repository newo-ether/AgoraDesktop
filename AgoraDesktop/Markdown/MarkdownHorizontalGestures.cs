using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AgoraDesktop;

// The parse loop is the sole waiter. Each viewport holds its own gesture,
// and detaching the entire presenter always releases the publication barrier.
internal sealed class MarkdownHorizontalGestures
{
    private readonly HashSet<ScrollViewer> _owners = [];
    private readonly MarkdownView _owner;
    private TaskCompletionSource? _wake;
    public bool Active => _owners.Count != 0;
    public void Invalidate() => _wake?.TrySetResult();

    public MarkdownHorizontalGestures(MarkdownView owner)
    {
        _owner = owner;
        owner.DetachedFromVisualTree += (_, _) => Detach();
    }

    private void Detach()
    {
        _owners.Clear();
        Invalidate();
    }

    public async Task WaitAsync()
    {
        if (!Active) return;
        _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await _wake.Task; }
        finally { _wake = null; }
    }

    public void Track(ScrollViewer viewport)
    {
        bool pressed = false;
        DispatcherTimer? idle = null;
        void Release()
        {
            idle?.Stop();
            if (_owners.Remove(viewport) && !Active) Invalidate();
        }
        viewport.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressed = e.GetCurrentPoint(viewport).Properties.IsLeftButtonPressed;
        }, RoutingStrategies.Tunnel, true);
        void EndPress()
        {
            pressed = false;
            Release();
        }
        viewport.AddHandler(InputElement.PointerReleasedEvent, (_, _) => EndPress(), RoutingStrategies.Tunnel, true);
        viewport.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => EndPress(), RoutingStrategies.Bubble, true);
        viewport.DetachedFromVisualTree += (_, _) => EndPress();
        viewport.ScrollChanged += (_, e) =>
        {
            if (TopLevel.GetTopLevel(viewport) == null || !_owner.IsStreaming || e.Source != viewport || e.OffsetDelta.X == 0 ||
                viewport.Extent.Width <= viewport.Viewport.Width) return;
            _owners.Add(viewport);
            if (idle == null)
            {
                idle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
                idle.Tick += (_, _) => Release();
            }
            idle.Stop();
            if (!pressed) idle.Start();
        };
    }
}
