using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution.Sync;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class LibraryReviewDialog : WebPageDialog
{
    private readonly LibraryReview review;
    private readonly int kind;
    private readonly string peer;
    private readonly TextBox rename = MaterialControls.TextField("LibraryRename");
    private readonly Button save = MaterialControls.DialogAction("Save", "ApplyLibrary");
    private readonly StackPanel compare = new() { Spacing = 12 };
    private readonly Grid cards = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly ScrollViewer scroll;
    private readonly StackPanel header = new() { Spacing = 4 };
    private readonly TextBlock invalid = Label(Get("Name already exists or is invalid"), "Error");
    private readonly List<Border> versions = [];
    private LibraryOption? selected;
    private bool details;
    private Vector previousOffset;
    public int RequestedIndex { get; private set; }
    public LibraryOption? Choice { get; private set; }
    public string Rename { get; private set; } = "";

    internal LibraryReviewDialog(LibraryReview review, int kind, string category, string peer,
        bool reduced, bool stale) : base(Get("Compare Versions"), reduced)
    {
        this.review = review;
        this.kind = kind;
        this.peer = peer;
        RequestedIndex = review.Index;
        PreferredWidth = review.Options.Count(o => !o.Destructive) > 1 ? 840 : 560;
        Heading.TextWrapping = TextWrapping.Wrap;
        Section.Children.Clear();
        Section.Margin = new Thickness(0, 2, 8, 2);
        scroll = (ScrollViewer)Surface.Child!;
        Surface.Child = null;
        var frame = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(24, 20, 16, 16) };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(Footer, 2);
        Footer.Margin = new Thickness(0, 12, 8, 0);
        frame.Children.Add(header);
        frame.Children.Add(scroll);
        frame.Children.Add(Footer);
        Surface.Child = frame;
        header.Children.Add(Label(category, "Primary", 13, FontWeight.SemiBold));
        header.Children.Add(Heading);
        Heading.Margin = new Thickness(0, 0, 8, 12);
        if (stale)
            compare.Children.Add(Label(Get(kind is 2 or 3 && review.Options.Count(o => !o.Destructive) == 1
                ? "Name already exists or is invalid" : "Versions changed. Review again before saving."), "Error"));
        var hint = Label(Get("Choose one version for both devices.") +
            (kind is 1 or 4 ? " " + Get("This may change future model requests.") : ""), "Muted");
        if (review.Count > 1)
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10 };
            hint.VerticalAlignment = VerticalAlignment.Center;
            var navigation = Pager(review.Index, review.Count, index =>
            {
                RequestedIndex = index;
                Dismiss("page");
            });
            Grid.SetColumn(navigation, 1);
            row.Children.Add(hint);
            row.Children.Add(navigation);
            compare.Children.Add(row);
        }
        else compare.Children.Add(hint);
        compare.Children.Add(cards);
        foreach (var option in review.Options.Where(o => !o.Destructive)) AddCard(option);
        cards.SizeChanged += (_, _) => ArrangeCards();
        ArrangeCards();
        rename.PlaceholderText = Get(kind == 1 ? "New title (optional)" : "Rename selected file (optional, .md)");
        AutomationProperties.SetName(rename, rename.PlaceholderText);
        rename.TextChanged += (_, _) => Validate();
        compare.Children.Add(rename);
        compare.Children.Add(invalid);
        foreach (var option in review.Options.Where(o => o.Destructive))
        {
            var remove = ActionButton(option.Clear ? "Clear Active Memory on both devices" : "Delete on both devices",
                "RemoveLibrary", () => ConfirmRemoval(option), true);
            remove.HorizontalAlignment = HorizontalAlignment.Left;
            compare.Children.Add(remove);
        }
        save.Click += (_, _) =>
        {
            Validate();
            if (!save.IsEnabled) return;
            Choice = selected;
            Rename = rename.Text ?? "";
            Dismiss("save");
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (details && e.Key == Key.Escape) { e.Handled = true; ShowCompare(); }
        }, RoutingStrategies.Tunnel);
        ShowCompare();
    }

    private void ShowCompare()
    {
        details = false;
        Heading.Text = Get("Compare Versions");
        Section.Children.Clear();
        Section.Children.Add(compare);
        Footer.Children.Clear();
        Footer.Children.Add(ActionButton("Cancel", "CancelLibrary", () => Dismiss()));
        Footer.Children.Add(save);
        Validate();
        scroll.Offset = previousOffset;
        Focus();
    }

    private void Validate()
    {
        rename.IsVisible = selected?.Name != null;
        invalid.IsVisible = rename.IsVisible && !LibraryReview.ValidRename(kind, rename.Text ?? "");
        save.IsEnabled = selected != null && !invalid.IsVisible;
        save.Classes.Set("filledAction", save.IsEnabled);
    }

    private static TextBlock Label(string text, string role = "OnSurface", double size = 14, FontWeight? weight = null)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size,
            LineHeight = size + 6, FontWeight = weight ?? FontWeight.Normal };
        label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable(role));
        return label;
    }

    private static Button ActionButton(string title, string name, Action action, bool destructive = false)
    {
        var button = MaterialControls.DialogAction(title, name);
        if (destructive) button.Bind(Button.ForegroundProperty, button.GetResourceObservable("Error"));
        button.Click += (_, _) => action();
        return button;
    }

    private static StackPanel Pager(int index, int count, Action<int> move)
    {
        var result = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Add(string text, string name, int target)
        {
            var button = ActionButton(name, "Library" + name, () => move(target));
            if (name == "Next") AutomationProperties.SetName(button, Get("Next Item"));
            button.Content = text;
            button.MinWidth = 36;
            button.IsEnabled = target >= 0 && target < count;
            result.Children.Add(button);
        }
        Add("←", "Previous", index - 1);
        var position = Label($"{index + 1} / {count}", "Primary", 13, FontWeight.SemiBold);
        position.VerticalAlignment = VerticalAlignment.Center;
        result.Children.Add(position);
        Add("→", "Next", index + 1);
        return result;
    }

    private string SourceLabel(LibraryOption option) => option.Source switch
    {
        LibrarySource.Local => Get("This Device"),
        LibrarySource.Peer => peer,
        LibrarySource.Both => Get("Both Devices"),
        _ => Get("Local Copy")
    };

    private void ArrangeCards()
    {
        bool horizontal = versions.Count > 1 && cards.Bounds.Width >= 300 * versions.Count;
        int columns = horizontal ? versions.Count : 1;
        if (cards.ColumnDefinitions.Count == columns) return;
        cards.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns)));
        cards.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", horizontal ? 1 : Math.Max(1, versions.Count))));
        for (int i = 0; i < versions.Count; i++)
        {
            Grid.SetColumn(versions[i], horizontal ? i : 0);
            Grid.SetRow(versions[i], horizontal ? 0 : i);
        }
    }

    private void AddCard(LibraryOption option)
    {
        var source = SourceLabel(option);
        var radio = new MaterialRadioButton
        {
            Name = "LibraryVersion" + versions.Count, GroupName = "library-versions",
            Content = Label(source, "OnSurface", 14, FontWeight.SemiBold), Padding = new Thickness(8, 10)
        };
        AutomationProperties.SetName(radio, source + " " + option.Name);
        var preview = ActionButton("Preview Version", "PreviewLibrary" + versions.Count, () => Preview(option));
        Grid.SetColumn(preview, 1);
        var top = new Grid { ColumnDefinitions = new("*,Auto"), Children = { radio, preview } };
        var stack = new StackPanel { Spacing = 6, Children = { top } };
        var card = new Border { CornerRadius = new CornerRadius(24), Padding = new Thickness(10, 6, 10, 16),
            BorderThickness = new Thickness(2), Child = stack, Name = "LibraryCard" + versions.Count };
        var body = new StackPanel { Spacing = 5, Margin = new Thickness(8, 0), Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand) };
        stack.Children.Add(body);
        foreach (var (field, value) in option.Fields)
        {
            int? offset = null;
            foreach (var other in review.Options)
            {
                if (!other.Fields.TryGetValue(field, out string? otherValue) || value == otherValue) continue;
                int prefix = value.AsSpan().CommonPrefixLength(otherValue.AsSpan());
                offset = Math.Min(offset ?? prefix, prefix);
            }
            if (field != LibraryField.Name || offset != null)
                body.Children.Add(Label(Get(field.ToString()) + (offset == null ? "" : " · " + Get("Changed")),
                    offset == null ? "Muted" : "Primary", 12, FontWeight.SemiBold));
            var content = Label(value.Length == 0 ? "—" : Excerpt(value, offset), "OnSurface",
                field == LibraryField.Name ? 16 : 14, field == LibraryField.Name ? FontWeight.SemiBold : FontWeight.Normal);
            content.MaxLines = offset != null || field == LibraryField.Content ? 5 : 2;
            content.TextTrimming = TextTrimming.CharacterEllipsis;
            body.Children.Add(content);
        }
        IDisposable? fill = null, stroke = null;
        void Paint(bool active)
        {
            fill?.Dispose();
            stroke?.Dispose();
            fill = card.Bind(Border.BackgroundProperty, card.GetResourceObservable(active ? "PrimaryContainer" : "Surface"));
            stroke = card.Bind(Border.BorderBrushProperty, card.GetResourceObservable(active ? "Primary" : "Surface"));
        }
        Paint(false);
        body.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(body).Properties.IsLeftButtonPressed) return;
            radio.IsChecked = true;
            radio.Focus();
        };
        radio.IsCheckedChanged += (_, _) =>
        {
            Paint(radio.IsChecked == true);
            if (radio.IsChecked != true) return;
            selected = option;
            rename.Text = "";
            Validate();
        };
        versions.Add(card);
        cards.Children.Add(card);
    }

    private static int Boundary(string value, int index) =>
        index > 0 && index < value.Length && char.IsLowSurrogate(value[index]) ? index - 1 : index;

    internal static string Excerpt(string value, int? offset)
    {
        int start = offset is > 0 ? Math.Max(offset.Value - 22, value.LastIndexOf('\n', offset.Value - 1) + 1) : 0;
        int from = Boundary(value, start);
        int to = Boundary(value, Math.Min(value.Length, from + 220));
        return (from > 0 ? "…" : "") + value[from..to] + (to < value.Length ? "…" : "");
    }

    private void ShowDetail(string title)
    {
        if (!details) previousOffset = scroll.Offset;
        details = true;
        Heading.Text = Get(title);
        Section.Children.Clear();
        scroll.Offset = default;
        Footer.Children.Clear();
        var back = ActionButton("Back", "BackLibrary", ShowCompare);
        Footer.Children.Add(back);
        back.Focus();
    }

    private void ConfirmRemoval(LibraryOption option)
    {
        ShowDetail(option.Clear ? "Clear Active Memory on Both Devices?" : "Delete on Both Devices?");
        foreach (var name in review.Options.Select(o => o.Name).OfType<string>().Distinct())
            Section.Children.Add(Label(name, "OnSurface", 16, FontWeight.SemiBold));
        Section.Children.Add(Label(Get(option.Clear ? "Clear Active Memory on both devices" : "Delete on both devices"), "Error"));
        Footer.Children.Add(ActionButton(option.Clear ? "Clear" : "Delete", "ConfirmLibraryRemoval", () =>
        {
            Choice = option;
            Dismiss("save");
        }, true));
    }

    private void Preview(LibraryOption option)
    {
        const int length = 2048;
        var fields = option.Fields.Select(f => (f.Key, Text: f.Key == LibraryField.Name && selected == option &&
            !string.IsNullOrEmpty(rename.Text) ? rename.Text : f.Value)).ToArray();
        int count = Math.Max(1, (fields.Sum(f => f.Text.Length) + length - 1) / length);
        void Page(int index)
        {
            ShowDetail("Preview Version");
            Section.Children.Add(Label(SourceLabel(option), "Primary", 15, FontWeight.SemiBold));
            if (count > 1) Footer.Children.Insert(0, Pager(index, count, Page));
            int offset = index * length;
            foreach (var (key, value) in fields)
            {
                int start = Boundary(value, Math.Clamp(offset, 0, value.Length));
                int end = Boundary(value, Math.Clamp(offset + length, 0, value.Length));
                bool empty = value.Length == 0 && offset <= 0 && offset + length > 0;
                offset -= value.Length;
                if (start == end && !empty) continue;
                var label = Label(Get(key.ToString()), "Muted", 13, FontWeight.SemiBold);
                label.Margin = new Thickness(0, 14, 0, 4);
                Section.Children.Add(label);
                Section.Children.Add(new SelectableTextBlock { Text = empty ? "—" : value[start..end],
                    TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21 });
            }
        }
        Page(0);
    }
}
