using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    // This consumes the same presentation objects as detail-sheet.js. Keep the sections
    // independent so a streamed result does not replace selected arguments or reload images.
    private sealed partial class ToolDetailPanel : StackPanel
    {
        private readonly MainWindow _window;
        private readonly StackPanel _request = new(), _meta = new(), _media = new(), _response = new();
        private JsonElement _previous, _previousImages;

        public ToolDetailPanel(MainWindow window)
        {
            _window = window;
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

        private static readonly FontFamily Mono = new("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono");

        private static SelectableTextBlock Label(string value, string ink = "OnSurface", int size = 13, int height = 19,
            bool mono = false, FontWeight? weight = null)
        {
            var label = new SelectableTextBlock
            {
                Text = value, FontSize = size, LineHeight = height, FontWeight = weight ?? FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top
            };
            if (mono) label.FontFamily = Mono;
            label.Bind(ForegroundProperty, label.GetResourceObservable(ink));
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
    }
}
