using System;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed partial class ToolDetailPanel
    {
        private SolidColorBrush Tint(string role, double opacity) =>
            new(((ISolidColorBrush)_window.FindResource(role)!).Color, opacity);

        private Border Output(string text) => Output(Label(text, mono: true));

        private Border Output(Control content, bool diff = false) => new()
        {
            Name = "ToolOutput", Padding = diff ? new Thickness(0, 6) : new Thickness(10),
            CornerRadius = new CornerRadius(10), Background = Tint("SurfaceHighest", .5),
            Child = content
        };

        private static Control PathLabel(JsonElement path)
        {
            var stack = new StackPanel { Name = "ToolPath" };
            stack.Children.Add(Label(TextOf(path, "name"), "Primary", mono: true));
            if (TextOf(path, "directory") is { Length: > 0 } directory)
            {
                var label = Label(directory, "Muted", 11, 15, weight: FontWeight.Medium);
                label.Opacity = .7;
                label.MaxLines = 1;
                label.TextWrapping = TextWrapping.NoWrap;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.FlowDirection = FlowDirection.RightToLeft;
                label.TextAlignment = TextAlignment.Left;
                stack.Children.Add(label);
            }
            return stack;
        }

        private static Control FileMeta(JsonElement path, string badge)
        {
            Control row = !Has(path) ? Pill(badge) : badge.Length == 0 ? PathLabel(path) :
                new ToolPair(PathLabel(path), Pill(badge));
            row.Margin = new Thickness(0, 0, 0, 8);
            return row;
        }

        private Border CodeRows(JsonElement item, string key)
        {
            var stack = Rows(item, key, CodeRow);
            stack.Name = "ToolCodeRows";
            return Output(stack);
        }

        private static TextBlock Gutter(string text, double opacity, bool align = true)
        {
            var label = new TextBlock
            {
                Text = text, FontFamily = Mono, FontSize = 13, LineHeight = 19, MinWidth = 16, Opacity = opacity,
                TextAlignment = align ? TextAlignment.Right : TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false
            };
            label.Bind(ForegroundProperty, label.GetResourceObservable("Muted"));
            return label;
        }

        private Control CodeRow(JsonElement row)
        {
            if (Flag(row, "gap")) return Gutter("⋯", .5, false);
            bool context = Flag(row, "context");
            var gutter = Gutter(Has(Field(row, "number")) ? TextOf(row, "number") : "—", context ? .3 : .5);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,10,*"), Children = { gutter } };
            string text = TextOf(row, "text");
            var code = Label(text, context ? "Muted" : "OnSurface", mono: true);
            if (context) code.Opacity = .75;
            int cursor = 0;
            foreach (var range in Values(row, "highlights"))
            {
                if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2 ||
                    !range[0].TryGetInt32(out int from) || !range[1].TryGetInt32(out int to) ||
                    from < cursor || to <= from || to > text.Length) continue;
                if (cursor == 0) code.Text = null;
                if (from > cursor) code.Inlines!.Add(new Run(text[cursor..from]));
                code.Inlines!.Add(new Run(text[from..to]) { Background = Tint("Primary", .22) });
                cursor = to;
            }
            if (cursor != 0 && cursor < text.Length) code.Inlines!.Add(new Run(text[cursor..]));
            Grid.SetColumn(code, 2);
            grid.Children.Add(code);
            return grid;
        }

        private void RenderDiff(JsonElement body)
        {
            string replaceAll = TextOf(body, "replaceAllLabel");
            Control File(JsonElement item)
            {
                var file = new StackPanel();
                string summary = TextOf(item, "operationLabel");
                if (summary.Length == 0) summary = TextOf(item, "editCount");
                if (Has(Field(item, "path")) || summary.Length != 0)
                    file.Children.Add(FileMeta(Field(item, "path"), summary));
                if (Has(Field(item, "moveTo"))) file.Children.Add(FileMeta(Field(item, "moveTo"), ""));
                file.Children.Add(Rows(item, "hunks", hunk => Hunk(hunk, replaceAll), 10));
                return file;
            }
            _response.Children.Add(Values(body, "files").Any() ? Rows(body, "files", File, 14) : File(body));
            _response.Children.Add(Gap(Muted(TextOf(body, "status"))));
        }

        private Control Hunk(JsonElement item, string replaceAll)
        {
            var section = new StackPanel { Name = "ToolDiff" };
            string index = TextOf(item, "index");
            if (index.Length > 0 || Flag(item, "replaceAll"))
            {
                var meta = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 0, 0, 4) };
                if (index.Length > 0) meta.Children.Add(Pill("#" + index));
                if (Flag(item, "replaceAll")) meta.Children.Add(Pill(replaceAll, true));
                section.Children.Add(meta);
            }
            section.Children.Add(Output(Rows(item, "lines", DiffLine), diff: true));
            return section;
        }

        private Control DiffLine(JsonElement line)
        {
            string kind = TextOf(line, "kind");
            var sign = new TextBlock
            {
                Text = kind switch { "removed" => "-", "added" => "+", _ => " " },
                FontFamily = Mono, FontSize = 13, LineHeight = 19, IsHitTestVisible = false
            };
            var code = Label(TextOf(line, "text"), kind == "context" ? "Muted" : "OnSurface", mono: true);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("14,*"), Children = { sign, code } };
            Grid.SetColumn(code, 1);
            var row = new Border { Child = grid, Padding = new Thickness(8, 0) };
            if (kind is "removed" or "added")
            {
                var brush = kind == "removed" ? Tint("Error", 1) : new SolidColorBrush(Color.Parse("#2DA44E"));
                sign.Foreground = brush;
                row.Background = new SolidColorBrush(brush.Color, .12);
            }
            return row;
        }

        private Control SearchResults(JsonElement body)
        {
            var stack = Rows(body, "results", (row, index) =>
            {
                string url = TextOf(row, "url");
                var labels = new StackPanel();
                var title = Label(TextOf(row, "title"), size: 16, height: 24, weight: FontWeight.SemiBold);
                labels.Children.Add(title);
                if (TextOf(row, "snippet") is { Length: > 0 } snippet)
                {
                    var summary = Label(snippet, "Muted");
                    summary.Margin = new Thickness(0, 4, 0, 0);
                    labels.Children.Add(summary);
                }
                if (url.Length != 0)
                {
                    var address = Label(url, "Primary", 11, 15, weight: FontWeight.Medium);
                    address.MaxLines = 1;
                    address.Margin = new Thickness(0, 6, 0, 0);
                    address.TextTrimming = TextTrimming.CharacterEllipsis;
                    labels.Children.Add(address);
                }
                var container = new Border();
                if (index != 0)
                {
                    container.BorderThickness = new Thickness(0, 1, 0, 0);
                    container.BorderBrush = Tint("OutlineVariant", .35);
                }
                if (Agora.Execution.CitationPolicy.SafeHttpUrl(TextOf(row, "safeUrl")) is { } safe)
                {
                    labels.IsHitTestVisible = false;
                    var link = new MaterialButton
                    {
                        Name = "SearchResult", Content = labels, Padding = new Thickness(8, 12),
                        CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = Brushes.Transparent,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };
                    link.Click += async (_, _) =>
                    {
                        try { if (!await _window.Launcher.LaunchUriAsync(new Uri(safe))) _window.Notice(safe); }
                        catch (Exception e) { _window.Notice(e.Message); }
                    };
                    container.Child = link;
                }
                else container.Child = new Border { Child = labels, Padding = new Thickness(8, 12) };
                return container;
            }, estimate: 80);
            stack.Margin = new Thickness(-8, 0);
            return stack;
        }
    }
}
