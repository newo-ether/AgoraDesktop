using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

// Use the textbox's shaped lines and scroll offset so wrapped variables stay aligned.
internal sealed class PromptChipLayer : Control
{
    private readonly TextBox input;
    private readonly PromptDocument document;
    public PromptChipLayer(TextBox input, PromptDocument document)
    {
        this.input = input;
        this.document = document;
        IsHitTestVisible = false;
        input.AddHandler(ScrollViewer.ScrollChangedEvent, (_,_) => InvalidateVisual(), Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        input.PropertyChanged += (_,args) =>
        {
            if (args.Property == TextBox.SelectionStartProperty || args.Property == TextBox.SelectionEndProperty) InvalidateVisual();
        };
    }

    public override void Render(DrawingContext context)
    {
        if (document.Spans.Count == 0 || input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter
            || presenter.TranslatePoint(default, this) is not { } origin || presenter.Text != document.Display) return;
        var layout = presenter.TextLayout;
        var viewport = new Rect(Bounds.Size).Deflate(input.Padding + input.BorderThickness);
        using var clip = context.PushClip(viewport);
        var bg = this.FindResource("Selection") as IBrush;
        var ink = this.FindResource("OnSelection") as IBrush;
        var face = new Typeface(input.FontFamily, weight: FontWeight.SemiBold);
        int start = Math.Min(input.SelectionStart, input.SelectionEnd);
        int end = Math.Max(input.SelectionStart, input.SelectionEnd);
        int lineIndex = layout.GetLineIndexFromCharacterIndex(
            layout.HitTestPoint(new Point(0, viewport.Top - origin.Y)).TextPosition, false);
        if (lineIndex < 0) return;

        // A variable can cover more than one shaped line. Paint only the visible
        // fragment on each line, leaving native selection and caret ink unobstructed.
        foreach (var part in document.Spans)
        {
            if (!part.Chip || (start < part.Offset + part.Length && end > part.Offset)) continue;
            while (lineIndex < layout.TextLines.Count)
            {
                var line = layout.TextLines[lineIndex];
                int lineEnd = line.FirstTextSourceIndex + line.Length;
                if (lineEnd <= part.Offset) { lineIndex++; continue; }
                if (line.FirstTextSourceIndex >= part.Offset + part.Length) break;
                int first = Math.Max(line.FirstTextSourceIndex, part.Offset);
                int last = Math.Min(lineEnd, part.Offset + part.Length);
                var bounds = layout.HitTestTextRange(first, last - first).ToArray();
                if (bounds.Length > 0)
                {
                    var target = bounds.Aggregate((a, b) => a.Union(b)).Translate(new Vector(origin.X, origin.Y));
                    if (target.Top >= viewport.Bottom) return;
                    if (target.Width > 0 && target.Bottom > viewport.Top)
                    {
                        var text = new FormattedText(document.Display[first..last], CultureInfo.CurrentCulture,
                            FlowDirection.LeftToRight, face, input.FontSize, ink);
                        context.DrawRectangle(bg, null, target, 6, 6);
                        double scale = Math.Min(1, target.Width / Math.Max(1, text.WidthIncludingTrailingWhitespace));
                        using var fit = context.PushTransform(Matrix.CreateScale(scale, 1)
                            * Matrix.CreateTranslation(target.X, target.Center.Y - text.Height / 2));
                        context.DrawText(text, default);
                    }
                }
                if (last == part.Offset + part.Length) break;
                lineIndex++;
            }
        }
    }
}
