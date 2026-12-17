using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed partial class ToolDetailPanel
    {
        private StackPanel Document(JsonElement document)
        {
            var stack = new StackPanel { Spacing = 12 };
            if (Has(Field(document, "text")))
                stack.Children.Add(Label(TextOf(document, "text"), mono: true));
            else
                stack.Children.Add(Rows(document, "roots", node => JsonNode(node, 0), 12));
            if (TextOf(document, "marker") is { Length: > 0 } marker)
                stack.Children.Add(Muted(marker));
            return stack;
        }

        private Control JsonNode(JsonElement node, int depth)
        {
            if (TextOf(node, "emptyText") is { Length: > 0 } empty) return Muted(empty);
            switch (TextOf(node, "type"))
            {
                case "scalar":
                    string kind = TextOf(node, "kind");
                    string content = kind == "NULL" && Flag(node, "complete") ? "—" : TextOf(node, "content");
                    return kind == "STRING" ? Label(content) : Label(content, "Tertiary", mono: true);
                case "array":
                    return Rows(node, "values", (value, index) =>
                        new ToolPair(Pill((index + 1).ToString(), json: true), JsonNode(value, depth))
                        { Margin = new Thickness(0, 2) }, estimate: 25);
                default:
                    return Rows(node, "entries", entry => JsonEntry(entry, depth), estimate: 23);
            }
        }

        private Control JsonEntry(JsonElement entry, int depth)
        {
            var value = Field(entry, "value");
            var key = TextOf(entry, "key");
            string content = TextOf(value, "content");
            bool block = TextOf(value, "type") == "scalar" && TextOf(value, "kind") == "STRING" &&
                (content.Length > 40 || content.Contains('\n'));
            bool nested = Has(value) && TextOf(value, "type") != "scalar" && !Has(Field(value, "emptyText"));
            Control? badge = key.Length > 0 || Flag(entry, "keyComplete") ? Pill(key, key: true, json: true) : null;
            Control? inline = nested ? Muted(TextOf(value, "type") == "object" ? "{…}" : "[…]") :
                Has(value) && !block ? JsonNode(value, 0) : null;
            var entryPanel = new StackPanel { Margin = new Thickness(0, 1) };
            if (badge != null && inline != null) entryPanel.Children.Add(new ToolPair(badge, inline));
            else if ((badge ?? inline) is { } label) entryPanel.Children.Add(label);
            if (block || nested)
            {
                var body = JsonNode(value, nested ? depth + 1 : 0);
                entryPanel.Children.Add(new JsonIndent(nested ? (depth + 1) * 16 : 0)
                {
                    Margin = new Thickness(0, 2, 0, 0), Child = body
                });
            }
            return entryPanel;
        }

        // Use the WebUI depth step, leaving enough space for values on narrow screens.
        private sealed class JsonIndent(double step) : Decorator
        {
            private double Inset(double width) => Math.Clamp(width - 140, 0, step);

            protected override Size MeasureOverride(Size availableSize)
            {
                double left = Inset(availableSize.Width);
                Child!.Measure(new Size(availableSize.Width - left, availableSize.Height));
                return new Size(left + Child.DesiredSize.Width, Child.DesiredSize.Height);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                double left = Inset(finalSize.Width);
                Child!.Arrange(new Rect(left, 0, finalSize.Width - left, finalSize.Height));
                return finalSize;
            }
        }

        // Like flex: the short label uses its natural width. A long key must not
        // consume the whole row or prevent a long path/value from wrapping.
        private sealed class ToolPair : Panel
        {
            public ToolPair(Control first, Control second) => Children.AddRange([first, second]);

            protected override Size MeasureOverride(Size availableSize)
            {
                var left = Children[0];
                var right = Children[1];
                left.Measure(new Size(availableSize.Width * .55, availableSize.Height));
                double start = left.DesiredSize.Width + 8;
                right.Measure(new Size(Math.Max(0, availableSize.Width - start), availableSize.Height));
                return new Size(start + right.DesiredSize.Width, Math.Max(left.DesiredSize.Height, right.DesiredSize.Height));
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                var left = Children[0];
                double width = Math.Min(finalSize.Width, left.DesiredSize.Width);
                left.Arrange(new Rect(0, 0, width, finalSize.Height));
                Children[1].Arrange(new Rect(width + 8, 0, Math.Max(0, finalSize.Width - width - 8), finalSize.Height));
                return finalSize;
            }
        }

        private static StackPanel Rows(JsonElement item, string key, Func<JsonElement, Control> render,
            double spacing = 0, double estimate = 19) =>
            Rows(item, key, (value, _) => render(value), spacing, estimate);

        // The sheet already owns a ScrollViewer. Materialize distant groups of rows
        // only near that viewport, preserving the measured height once scrolled past.
        private static StackPanel Rows(JsonElement item, string key, Func<JsonElement, int, Control> render,
            double spacing = 0, double estimate = 19)
        {
            var stack = new StackPanel { Spacing = spacing };
            var values = Field(item, key);
            if (values.ValueKind != JsonValueKind.Array) return stack;
            if (values.GetArrayLength() <= 96)
            {
                int index = 0;
                foreach (var row in values.EnumerateArray()) stack.Children.Add(render(row, index++));
                return stack;
            }
            int start = 0;
            foreach (var chunk in values.EnumerateArray().Chunk(32))
            {
                int first = start;
                start += chunk.Length;
                var host = new Border { Height = chunk.Length * (estimate + spacing) - spacing };
                host.EffectiveViewportChanged += (_, e) =>
                {
                    var view = e.EffectiveViewport;
                    bool near = view.Bottom >= -300 && view.Top <= host.Bounds.Height + 300 && view.Width > 0;
                    if (near && host.Child == null)
                    {
                        var panel = new StackPanel { Spacing = spacing };
                        for (int index = 0; index < chunk.Length; index++) panel.Children.Add(render(chunk[index], first + index));
                        host.Height = double.NaN;
                        host.Child = panel;
                    }
                    else if (!near && host.Child != null && !host.IsKeyboardFocusWithin && host.Bounds.Height > 0)
                    {
                        host.Height = host.Bounds.Height;
                        host.Child = null;
                    }
                };
                stack.Children.Add(host);
            }
            return stack;
        }
    }
}
