using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System;
using Avalonia.Automation;
using Avalonia.Controls.Documents;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia;

namespace AgoraDesktop;

// Keep sections independent so streamed results preserve selection and loaded images.
internal sealed class ToolDetailPanel : StackPanel
{
    private readonly string mediaRoot;
    private readonly Func<bool> reducedMotion;
    private readonly Func<MessageAttachment[], int, string, Task> view;
    private readonly Func<string, Color> color;
    private readonly Func<Uri, Task<bool>> launch;
    private readonly Action<string> notice;
    private readonly StackPanel _request = new(), _meta = new(), _media = new(), _response = new();
    private JsonElement _previous, _previousImages;

    public ToolDetailPanel(string mediaRoot, Func<bool> reducedMotion,
        Func<MessageAttachment[], int, string, Task> view, Func<string, Color> color,
        Func<Uri, Task<bool>> launch, Action<string> notice)
    {
        this.mediaRoot = mediaRoot;
        this.reducedMotion = reducedMotion;
        this.view = view;
        this.color = color;
        this.launch = launch;
        this.notice = notice;
        Children.AddRange([_request, _meta, _media, _response]);
    }

    private static JsonElement Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    private static bool Has(JsonElement value) => value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    private static bool Flag(JsonElement item, string name) => Field(item, name).ValueKind == JsonValueKind.True;
    private static string TextOf(JsonElement item, string name) => Field(item, name).ToString();
    private static JsonElement.ArrayEnumerator Values(JsonElement item, string name) =>
        Field(item, name) is { ValueKind: JsonValueKind.Array } values ? values.EnumerateArray() : Empty.EnumerateArray();
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(Array.Empty<int>());
    private static bool Same(JsonElement a, JsonElement b) =>
        a.ValueKind == b.ValueKind && (!Has(a) || JsonElement.DeepEquals(a, b));

    public void Update(JsonElement segment, JsonElement detail)
    {
        var body = Field(detail, "body");
        string kind = TextOf(detail, "kind"), device = TextOf(detail, "device");
        bool Changed(params string[] keys) => !Has(_previous) ||
            keys.Any(key => !Same(Field(_previous, key), Field(detail, key)));
        if (Changed("argumentsLabel", "arguments", "codeArgument", "searchProvider"))
        {
            _request.Children.Clear();
            var document = Field(detail, "arguments");
            var code = Field(detail, "codeArgument");
            if (Has(document) || Has(code))
            {
                _request.Children.Add(Heading(TextOf(detail, "argumentsLabel"), false));
                if (Has(document)) _request.Children.Add(Document(document));
                if (Has(code))
                {
                    var name = Label(TextOf(code, "name"), "Muted", 11, 15, mono: true);
                    name.Opacity = .7;
                    name.Margin = new Thickness(0, Has(document) ? 8 : 0, 0, 4);
                    _request.Children.Add(name);
                    _request.Children.Add(Values(code, "rows").Any()
                        ? CodeRows(code, "rows") : Output(TextOf(code, "text")));
                }
            }
            if (Field(detail, "searchProvider") is { ValueKind: JsonValueKind.String } provider)
            {
                var providerLabel = Heading(provider.GetString() ?? "", false);
                if (_request.Children.Count > 0) providerLabel.Margin = new Thickness(0, 8, 0, 0);
                _request.Children.Add(providerLabel);
            }
            _request.Margin = new Thickness(0, 0, 0, _request.Children.Count == 0 ? 0 : 18);
        }

        if (Changed("kind", "device", "resultLabel") ||
            TextOf(Field(_previous, "body"), "type") != TextOf(body, "type"))
        {
            _meta.Children.Clear();
            if (kind == "MCP")
                _meta.Children.Add(Pills("MCP", device, true, 18));
            _meta.Children.Add(Heading(TextOf(detail, "resultLabel"), true));
            if (device.Length != 0 && kind != "MCP" && TextOf(body, "type") != "shell" &&
                (kind.StartsWith("SHELL_", StringComparison.Ordinal) || kind.StartsWith("FILE_", StringComparison.Ordinal)))
                _meta.Children.Add(Pills(device, null));
        }

        var source = Field(segment, "toolImages");
        if (Changed("images", "squareCrop", "imageLabel", "imageFailedLabel") || !Same(source, _previousImages))
        {
            _media.Children.Clear();
            if (ToolImages(detail, source) is { } images) _media.Children.Add(images);
            _previousImages = source;
        }

        if (Changed("body", "supplemental"))
        {
            _response.Children.Clear();
            RenderBody(body);
            foreach (var more in Values(detail, "supplemental"))
            {
                var document = Document(more);
                document.Margin = new Thickness(0, 0, 0, 18);
                _response.Children.Add(document);
            }
        }
        _previous = detail;
    }

    private void RenderBody(JsonElement body)
    {
        var children = _response.Children;
        string type = TextOf(body, "type"), text = TextOf(body, "text"), output = TextOf(body, "output");
        switch (type)
        {
            case "active":
            case "failed":
            case "stopped":
                children.Add(type == "active" ? Label(text, "Primary", 12, 17) : Terminal(text));
                if (output.Length > 0) children.Add(Gap(Output(output)));
                break;
            case "muted":
                children.Add(Muted(text));
                break;
            case "documents":
                children.Add(Rows(body, "values", Document, 12));
                break;
            case "shell":
                children.Add(Pills(TextOf(body, "status"), TextOf(body, "device"), true));
                if (TextOf(body, "error") is { Length: > 0 } error) children.Add(Gap(Terminal(error)));
                if (Has(Field(body, "output"))) children.Add(Gap(Output(output)));
                if (Field(body, "metadata") is var metadata && Has(metadata)) children.Add(Gap(Document(metadata)));
                break;
            case "paths":
                children.Add(Rows(body, "values", PathLabel, 7));
                break;
            case "search":
                children.Add(SearchResults(body));
                break;
            case "grep":
                children.Add(Rows(body, "groups", group =>
                    new StackPanel { Spacing = 6, Children = { PathLabel(Field(group, "path")), CodeRows(group, "rows") } }, 14));
                break;
            case "file":
                if (Has(Field(body, "path")) || Has(Field(body, "lineCount")))
                    children.Add(FileMeta(Field(body, "path"), TextOf(body, "lineCount")));
                string content = TextOf(body, "content");
                children.Add(content.Length == 0 ? Muted(TextOf(body, "emptyText")) :
                    Has(Field(body, "lines")) ? CodeRows(body, "lines") : Output(content));
                if (TextOf(body, "truncationText") is { Length: > 0 } note) children.Add(Gap(Muted(note)));
                break;
            case "edit":
                RenderDiff(body);
                break;
        }
    }

    private static Control Gap(Control item)
    {
        item.Margin = new Thickness(0, 8, 0, 0);
        return item;
    }

    private static readonly FontFamily Mono = AgoraFontCollection.Code;

    private static SelectableTextBlock Label(string value, string ink = "OnSurface", int size = 13, int height = 19,
        bool mono = false, FontWeight? weight = null)
    {
        var label = new SelectableTextBlock
        {
            Text = value, FontSize = size, LineHeight = height, FontWeight = weight ?? FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top
        };
        if (mono) label.FontFamily = Mono;
        label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable(ink));
        return label;
    }

    private static TextBlock Muted(string value) => Label(value, "Muted", 12, 17);

    private static TextBlock Terminal(string value)
    {
        var label = Label(value, "Muted", 16, 24);
        label.Opacity = .55;
        return label;
    }

    private static TextBlock Heading(string title, bool result)
    {
        var label = Label(title, "Muted", 12, 17, weight: FontWeight.SemiBold);
        label.Margin = new Thickness(0, 0, 0, result ? 6 : 5);
        return label;
    }

    private static Control Pill(string value, bool emphasized = false, bool key = false, bool json = false)
    {
        var label = Label(value, emphasized ? "OnPrimaryContainer" : key ? "Primary" : "Muted",
            12, 17, weight: FontWeight.Medium);
        if (json) label.Name = key ? "ToolJsonKey" : "ToolArrayIndex";
        else
        {
            label.MaxLines = 1;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        var pill = new Border
        {
            CornerRadius = new CornerRadius(999), Padding = json ? new Thickness(6, 2) : new Thickness(7, 3),
            Child = label, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left
        };
        pill.Bind(BackgroundProperty, pill.GetResourceObservable(emphasized ? "PrimaryContainer" : "SurfaceHighest"));
        return pill;
    }

    private static Control Pills(string? first, string? second, bool emphasized = false, double bottom = 0)
    {
        var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 0, 0, bottom) };
        if (!string.IsNullOrEmpty(first)) panel.Children.Add(Pill(first, emphasized));
        if (!string.IsNullOrEmpty(second)) panel.Children.Add(Pill(second));
        return panel;
    }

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

    private SolidColorBrush Tint(string role, double opacity) =>
        new(color(role), opacity);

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
        label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("Muted"));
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
                    try { if (!await launch(new Uri(safe))) notice(safe); }
                    catch (Exception e) { notice(e.Message); }
                };
                container.Child = link;
            }
            else container.Child = new Border { Child = labels, Padding = new Thickness(8, 12) };
            return container;
        }, estimate: 80);
        stack.Margin = new Thickness(-8, 0);
        return stack;
    }

    private Control? ToolImages(JsonElement detail, JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Array || !Values(detail, "images").Any()) return null;
        string root = mediaRoot;
        string label = TextOf(detail, "imageLabel"), failure = TextOf(detail, "imageFailedLabel");
        bool square = Flag(detail, "squareCrop");
        var loaded = new SortedDictionary<int, MessageAttachment>();
        var images = new StackPanel { Name = "ToolDetailImages", Spacing = 10, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var image in Values(detail, "images"))
        {
            int index = Field(image, "index").GetInt32();
            if (index < 0 || index >= source.GetArrayLength()) continue;
            string path = Flag(image, "unavailable") ? "" : TextOf(source[index], "path");
            double Ratio()
            {
                var w = Field(image, "width");
                var h = Field(image, "height");
                return w.ValueKind == JsonValueKind.Number && h.ValueKind == JsonValueKind.Number &&
                    w.GetDouble() > 0 && h.GetDouble() > 0 ? Math.Clamp(w.GetDouble() / h.GetDouble(), .55, 2.2) : 1;
            }
            var button = new MaterialButton
            {
                Name = "ToolImage", Padding = default, MinHeight = 0, MinWidth = 0, CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, ClipToBounds = true, IsHitTestVisible = false, Focusable = false
            };
            AutomationProperties.SetName(button, label);
            var frame = new Border { ClipToBounds = true, CornerRadius = new CornerRadius(12) };
            frame.Bind(BackgroundProperty, frame.GetResourceObservable("SurfaceHighest"));
            button.Content = frame;
            button.Click += async (_, e) =>
            {
                e.Handled = true;
                if (!loaded.ContainsKey(index)) return;
                int selected = loaded.Keys.TakeWhile(i => i < index).Count();
                await view(loaded.Values.ToArray(), selected, root);
            };
            // Keep the aspect-ratio box through load and failure. The decoder uses
            // OpenOwned for containment checks and discards stale async completions.
            var host = new ToolImageBox(square, Ratio()) { Child = button };
            host.EffectiveViewportChanged += (_, e) =>
            {
                var view = e.EffectiveViewport;
                if (view.Width <= 0 || view.Bottom < -400 || view.Top > host.Bounds.Height + 400)
                {
                    frame.Child = null;
                    button.Focusable = button.IsHitTestVisible = false;
                    return;
                }
                if (frame.Child != null) return;
                var preview = new AttachmentPreviewImage(path, root, false, reducedMotion(),
                    toolPreview: true, squareCrop: square);
                preview.Completed += success =>
                {
                    if (success) loaded[index] = new MessageAttachment(path, label, "image", false);
                    else loaded.Remove(index);
                    AutomationProperties.SetName(button, success ? label : failure);
                    button.Focusable = button.IsHitTestVisible = success;
                };
                frame.Child = preview;
            };
            images.Children.Add(host);
        }
        return images.Children.Count == 0 ? null : images;
    }

    private sealed class ToolImageBox(bool square, double ratio) : Decorator
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 420;
            var size = new Size(width, square ? width : Math.Clamp(width / ratio, 140, 420));
            Child?.Measure(size);
            return size;
        }
    }
}
