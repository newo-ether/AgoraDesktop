using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Markdig.Syntax.Inlines;

namespace AgoraDesktop;

internal sealed record MarkdownLink(int Start, int End, string Target, Uri? External, SolidColorBrush Ink);

internal sealed class MarkdownLinks(MarkdownView owner)
{
    private static readonly Cursor Hand = new(StandardCursorType.Hand);
    private static readonly Regex BarePaths = new(
        @"(?:shell://[^\s/]+/|[a-z]:[/\\]|/(?:home/agora|mnt/shared|storage/emulated/0|storage/self/primary|sdcard)/)[^\s<>\[\](){}""'，。；！？、【】（）]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal void AddLink(List<MarkdownLink> links, TextElement label, int start, int end, string? target)
    {
        if (end <= start || string.IsNullOrWhiteSpace(target)) return;
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            target = target[..MarkdownUrlParser.TrimmedLength(target)];
        var external = MarkdownUrlParser.SafeLink(target);
        if (external == null && (owner.Media == null || BarePaths.Match(target) is not { Success: true, Index: 0 })) return;
        // Replacing an inline's foreground on press invalidates TextLayout before
        // a quick release can hit-test the same glyph. Animate its brush instead.
        var ink = new SolidColorBrush();
        ink.Bind(SolidColorBrush.ColorProperty, owner.GetResourceObservable("Primary",
            brush => brush is ISolidColorBrush color ? color.Color : Colors.Transparent));
        label.Foreground = ink;
        links.Add(new(start, end, target, external, ink));
    }

    internal void AppendLiteral(InlineCollection target, LiteralInline literal, string value,
        List<MarkdownLink> links, ref int position)
    {
        for (var current = literal.Parent; current != null; current = current.Parent)
            if (current is LinkInline) { AppendRun(target, value, ref position); return; }
        if (literal.GetData(typeof(MarkdownUrlParser)) is string url && literal.Content.Length == value.Length)
        {
            var run = new Run(value);
            AddLink(links, run, position, position + value.Length, url);
            target.Add(run);
            position += value.Length;
            return;
        }
        if (owner.Media == null || !value.Contains('/') && !value.Contains('\\'))
        { AppendRun(target, value, ref position); return; }

        int start = 0;
        foreach (Match match in BarePaths.Matches(value))
        {
            if (match.Index > 0 && (char.IsAsciiLetterOrDigit(value[match.Index - 1]) ||
                value[match.Index - 1] is '/' or '\\' or ':' or '_')) continue;
            string path = match.Value.TrimEnd('.', ',', ';', '!', '?', ':');
            if (match.Index > start) AppendRun(target, value[start..match.Index], ref position);
            var run = new Run(path);
            AddLink(links, run, position, position + path.Length, path);
            target.Add(run);
            position += path.Length;
            start = match.Index + path.Length;
        }
        if (start < value.Length) AppendRun(target, value[start..], ref position);
    }

    // Native text selection handles the pointer in the class handler. Observe both
    // events even when handled and open once only for a click on the same glyph run.
    internal void BindLinks(SearchableTextBlock text, List<MarkdownLink> links)
    {
        if (links.Count == 0) return;
        var binding = owner.Media;
        MarkdownLink? At(Point point, out int character)
        {
            var hit = text.TextLayout.HitTestPoint(point);
            int index = character = hit.CharacterHit.FirstCharacterIndex;
            // Avalonia can report IsInside=false on wrapped lines even when it
            // resolves the correct character. Exclude empty space after the line.
            if (!hit.IsInside && !text.TextLayout.HitTestTextPosition(index).Contains(point)) return null;
            return links.FirstOrDefault(link => index >= link.Start && index < link.End);
        }

        (Point Point, MarkdownLink Link, IPointer Pointer, Rect Glyph)? press = null;
        FrameTimer? fade = null;
        SolidColorBrush? ink = null;
        void Clear()
        {
            fade?.Stop(); fade = null;
            if (ink != null) ink.Opacity = 1;
            ink = null;
        }
        void Animate(double target)
        {
            if (ink == null) return;
            fade?.Stop();
            var brush = ink;
            double from = brush.Opacity;
            long started = Environment.TickCount64;
            var easing = MotionClock.Standard;
            fade = new FrameTimer(text, () =>
            {
                double elapsed = Math.Clamp((Environment.TickCount64 - started) / 180d, 0, 1);
                brush.Opacity = from + (target - from) * easing.Ease(elapsed);
                if (elapsed < 1) return;
                fade?.Stop();
                if (target == 1) Clear();
            });
            fade.Start();
        }
        void Cancel()
        {
            if (press == null) return;
            press = null;
            Animate(1);
        }
        text.DetachedFromVisualTree += (_, _) => { press = null; Clear(); };
        text.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            Clear();
            var point = e.GetPosition(text);
            press = e.ClickCount == 1 && e.GetCurrentPoint(text).Properties.IsLeftButtonPressed &&
                At(point, out int index) is { } link ? (point, link, e.Pointer,
                    text.TextLayout.HitTestTextPosition(index)) : null;
            if (press is { } hit)
            {
                ink = hit.Link.Ink;
                Animate(.72);
            }
        }, RoutingStrategies.Tunnel, true);
        text.AddHandler(InputElement.PointerMovedEvent, (sender, e) =>
        {
            var point = e.GetPosition(text);
            if (press is { } start && (((Vector)(point - start.Point)).Length > 4 ||
                !e.GetCurrentPoint(text).Properties.IsLeftButtonPressed)) Cancel();
            if (At(point, out _) != null) text.Cursor = Hand;
            else text.ClearValue(InputElement.CursorProperty);
        }, RoutingStrategies.Tunnel, true);
        text.AddHandler(InputElement.PointerReleasedEvent, async (sender, e) =>
        {
            var down = press;
            Cancel();
            if (down is not { } start || e.Pointer != start.Pointer || e.InitialPressMouseButton != MouseButton.Left ||
                owner.Selection.Crossing || text.SelectionStart != text.SelectionEnd) return;
            var point = e.GetPosition(text);
            // A caret move can invalidate TextLayout between a fast press and
            // release. The originally pressed glyph is still a valid hit.
            if (((Vector)(point - start.Point)).Length > 4 ||
                !start.Glyph.Contains(point) && At(point, out _) != start.Link) return;
            e.Handled = true;
            if (!ReferenceEquals(binding, owner.Media)) return;
            if (start.Link.External is { } uri)
            {
                if (owner.OpenExternal != null) await owner.OpenExternal(uri);
                else if (TopLevel.GetTopLevel(owner) is { } top)
                {
                    try { await top.Launcher.LaunchUriAsync(uri); }
                    catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                }
            }
            else if (binding != null)
            {
                using var visit = new CancellationTokenSource();
                void Detached(object? source, VisualTreeAttachmentEventArgs args) => visit.Cancel();
                text.DetachedFromVisualTree += Detached;
                try { await binding.OpenLocal(start.Link.Target, visit.Token); }
                catch (OperationCanceledException) when (visit.IsCancellationRequested) { }
                finally { text.DetachedFromVisualTree -= Detached; }
            }
        }, RoutingStrategies.Bubble, true);
    }

    internal static void AppendRun(InlineCollection target, string value, ref int position)
    {
        target.Add(new Run(value));
        position += value.Length;
    }
}
