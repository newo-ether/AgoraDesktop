using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Markdig.Syntax;

namespace AgoraDesktop;

public sealed partial class MarkdownView
{
    private LinkReferenceDefinition[] _publishedDefinitions = [];
    private readonly MarkdownHorizontalGestures _horizontal = new();

    private static bool MetadataOnly(Block block, LinkReferenceDefinition[] metadata)
    {
        if (block is LinkReferenceDefinitionGroup or LinkReferenceDefinition) return true;
        if (metadata.Length == 0 || block is not (QuoteBlock or ListBlock or ListItemBlock)) return false;
        if (block is ContainerBlock { Count: > 0 } container)
            return container.All(child => MetadataOnly(child, metadata));
        return metadata.Any(d => d.Span.Start >= block.Span.Start && d.Span.End <= block.Span.End);
    }

    private static int VisibleBreaks(string source, int start, int end, LinkReferenceDefinition[] metadata, bool outer)
    {
        // Keep the original source and indices for copy/search. Only the separators
        // between visible blocks should contribute height around hidden definitions.
        if (metadata.Length > 0 && end > start)
        {
            int lo = 0, hi = metadata.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (metadata[mid].Span.Start < start) lo = mid + 1;
                else hi = mid;
            }
            if (lo < metadata.Length && metadata[lo].Span.Start < end)
            {
                if (outer) return 0;
                end = metadata[lo].Span.Start;
            }
        }
        return CountBreaks(source, start, end);
    }

    private void TrackHorizontalInteraction(ScrollViewer viewport) =>
        _horizontal.Track(viewport, () => _streaming);
}

// The parse loop is the sole waiter. Each viewport holds its own gesture,
// and detaching the entire presenter always releases the publication barrier.
internal sealed class MarkdownHorizontalGestures
{
    private readonly HashSet<ScrollViewer> owners = [];
    private TaskCompletionSource? wake;
    public bool Active => owners.Count != 0;
    public void Invalidate() => wake?.TrySetResult();

    public void Detach()
    {
        owners.Clear();
        Invalidate();
    }

    public async Task WaitAsync()
    {
        if (!Active) return;
        wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await wake.Task; }
        finally { wake = null; }
    }

    public void Track(ScrollViewer viewport, Func<bool> streaming)
    {
        bool pressed = false;
        DispatcherTimer? idle = null;
        void Release()
        {
            idle?.Stop();
            if (owners.Remove(viewport) && !Active) Invalidate();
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
            if (TopLevel.GetTopLevel(viewport) == null || !streaming() || e.Source != viewport || e.OffsetDelta.X == 0 ||
                viewport.Extent.Width <= viewport.Viewport.Width) return;
            owners.Add(viewport);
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
