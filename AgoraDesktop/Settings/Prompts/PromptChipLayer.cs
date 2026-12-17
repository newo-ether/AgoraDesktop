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
        using var clip = context.PushClip(new Rect(Bounds.Size).Deflate(10));
        var bg = this.FindResource("Selection") as IBrush;
        var ink = this.FindResource("OnSelection") as IBrush;
        foreach (var part in document.Spans)
        {
            if (!part.Chip || (Math.Min(input.SelectionStart,input.SelectionEnd) < part.Offset + part.Length &&
                Math.Max(input.SelectionStart,input.SelectionEnd) > part.Offset)) continue;
            var text = new FormattedText(document.Display.Substring(part.Offset,part.Length), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface(input.FontFamily, weight: FontWeight.SemiBold), input.FontSize, ink);
            foreach (var rect in presenter.TextLayout.HitTestTextRange(part.Offset,part.Length))
            {
                var target = rect.Translate(new Vector(origin.X,origin.Y));
                if (target.Width <= 0 || target.Bottom < 0 || target.Top >= Bounds.Height) continue;
                context.DrawRectangle(bg,null,target,6,6);
                using var fit = context.PushTransform(Matrix.CreateScale(target.Width / Math.Max(1,text.WidthIncludingTrailingWhitespace), 1)
                    * Matrix.CreateTranslation(target.X,target.Center.Y-text.Height/2));
                context.DrawText(text,default);
            }
        }
    }
}
