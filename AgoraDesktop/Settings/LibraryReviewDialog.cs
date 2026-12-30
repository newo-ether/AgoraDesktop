using System;
using System.Collections.Generic;
using System.Linq;
using Agora.Execution.Sync;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class LibraryReviewDialog : MaterialPageDialog
{
    private readonly LibraryReview review;
    private readonly int kind;
    private readonly string peer;
    private readonly TextBox rename = MaterialControls.TextField("LibraryRename");
    private readonly LibraryReviewSurface transition;
    private readonly Grid renameField;
    internal bool IsTransitioning => transition.IsTransitioning;
    private readonly Button save;
    private readonly Button renameButton;
    private readonly string title;
    private readonly string category;
    private readonly bool single;
    private bool editing;
    private readonly StackPanel compare = new() { Spacing = 12 };
    private readonly Grid cards = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly ScrollViewer scroll;
    private readonly StackPanel? navigation;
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
        this.category = category;
        var copies = review.Options.Where(o => !o.Destructive).ToArray();
        single = copies.Length == 1;
        if (single) selected = copies[0];
        editing = stale && selected?.Name != null;
        var names = copies.Select(o => o.Name).Distinct().ToArray();
        title = names.Length == 1 && !string.IsNullOrWhiteSpace(names[0]) ? names[0]!
            : single ? category : Get("Compare Versions");
        save = MaterialControls.DialogAction(single ? "Keep" : "Use version", "ApplyLibrary");
        PreferredWidth = copies.Length > 1 ? 820 : 500;
        Heading.MaxLines = 2;
        Heading.TextTrimming = TextTrimming.CharacterEllipsis;
        Heading.TextWrapping = TextWrapping.Wrap;
        Section.Children.Clear();
        Section.Margin = new Thickness(0, 2, 8, 2);
        scroll = (ScrollViewer)Surface.Child!;
        Surface.Child = null;
        var frame = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new Thickness(24, 20, 16, 16) };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(Footer, 2);
        Footer.Margin = new Thickness(0, 16, 8, 0);
        frame.Children.Add(scroll);
        frame.Children.Add(Footer);
        transition = new LibraryReviewSurface(frame, reduced);
        Surface.Child = transition;
        Surface.Bind(BackgroundProperty, Surface.GetResourceObservable("SurfaceHigh"));
        var titleRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12,
            Margin = new Thickness(0, 0, 8, 12) };
        Heading.VerticalAlignment = VerticalAlignment.Center;
        Heading.Margin = default;
        titleRow.Children.Add(Heading);
        frame.Children.Add(titleRow);
        if (review.Count > 1)
        {
            navigation = Pager(review.Index, review.Count, index =>
            {
                RequestedIndex = index;
                Dismiss("page");
            });
            Grid.SetColumn(navigation, 1);
            titleRow.Children.Add(navigation);
        }
        if (stale)
            compare.Children.Add(Label(Get(kind is 2 or 3 && single
                ? "Name already exists or is invalid" : "Versions changed. Review again before saving."), "Error"));
        compare.Children.Add(Label(Get(!single ? "Choose one version for both devices." : review.RemovedHere
            ? "Removed on this device. Keep it on both devices?" : "Keep this version on both devices?"), "OnSurface", 16));
        compare.Children.Add(cards);
        foreach (var option in copies) AddCard(option);
        cards.SizeChanged += (_, _) => ArrangeCards();
        ArrangeCards();
        if (kind is 1 or 4) compare.Children.Add(Label(Get("This may change future model requests."), "Muted", 13));
        rename.PlaceholderText = Get(kind == 1 ? "New title (optional)" : "Rename selected file (optional, .md)");
        AutomationProperties.SetName(rename, rename.PlaceholderText);
        rename.TextChanged += (_, _) => Validate();
        renameField = new Grid { Children = { rename } };
        rename.Padding = new Thickness(16, 12, 48, 12);
        var cancelEdit = MaterialControls.IconButton("CancelLibraryRename", Get("Cancel"),
            SettingsControls.Glyph(RoundedIcons.Clear), 40);
        cancelEdit.HorizontalAlignment = HorizontalAlignment.Right;
        cancelEdit.Margin = new Thickness(0, 0, 6, 0);
        cancelEdit.Click += (_, _) =>
        {
            transition.BeginChange();
            editing = false;
            rename.Text = "";
            Validate();
            renameButton?.Focus();
        };
        renameField.Children.Add(cancelEdit);
        renameButton = ActionButton("Rename", "RenameLibrary", () =>
        {
            transition.BeginChange();
            editing = true;
            Validate();
            rename.Focus();
            rename.BringIntoView();
        }, icon: RoundedIcons.Edit);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 12 };
        actions.Children.Add(renameButton);
        foreach (var option in review.Options.Where(o => o.Destructive))
        {
            var remove = ActionButton(option.Clear ? "Clear" : "Delete",
                "RemoveLibrary", () => ConfirmRemoval(option), true, RoundedIcons.Delete);
            actions.Children.Add(remove);
        }
        compare.Children.Add(actions);
        compare.Children.Add(renameField);
        compare.Children.Add(invalid);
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
        if (copies.Length == 0 && review.Options.Count == 1) ConfirmRemoval(review.Options[0]);
        else ShowCompare();
    }

    private void ShowCompare()
    {
        transition.BeginChange();
        details = false;
        Heading.Text = title;
        if (navigation != null) navigation.IsVisible = true;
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
        bool showField = editing && selected?.Name != null;
        bool showError = showField && !LibraryReview.ValidRename(kind, rename.Text ?? "");
        if (showError != invalid.IsVisible) transition.BeginChange();
        renameButton.IsVisible = !editing && selected?.Name != null;
        renameField.IsVisible = rename.IsVisible = showField;
        invalid.IsVisible = showError;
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

    private static Button ActionButton(string title, string name, Action action, bool destructive = false, string? icon = null)
    {
        var button = MaterialControls.DialogAction(title, name);
        if (icon != null)
        {
            var caption = (TextBlock)button.Content!;
            button.Content = null;
            var glyph = new MaterialIcon { Data = StreamGeometry.Parse(icon), Width = 18, Height = 18 };
            button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { glyph, caption } };
        }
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
        int index = versions.Count;
        var source = SourceLabel(option);
        var preview = ActionButton("Preview Version", "PreviewLibrary" + index, () => Preview(option));
        Grid.SetColumn(preview, 1);
        var top = new Grid { ColumnDefinitions = new("*,Auto"), Children = { preview } };
        if (single)
        {
            var metadata = new StackPanel { Margin = new Thickness(8, 4), VerticalAlignment = VerticalAlignment.Center };
            metadata.Children.Add(Label(source, "OnSurface", 15, FontWeight.SemiBold));
            if (option.Name != null) metadata.Children.Add(Label(category, "Muted", 13));
            top.Children.Add(metadata);
        }
        var stack = new StackPanel { Spacing = 10, Children = { top } };
        var card = new Border { CornerRadius = new CornerRadius(20), Padding = new Thickness(10, 10, 10, 18),
            BorderThickness = new Thickness(2), Child = stack, Name = "LibraryCard" + index };
        var body = new StackPanel { Spacing = 5, Margin = new Thickness(8, 0), Background = Brushes.Transparent,
            Cursor = single ? Cursor.Default : new Cursor(StandardCursorType.Hand) };
        stack.Children.Add(body);
        var changes = new List<(LibraryField Field, string Value)>();
        foreach (var (field, value) in option.Fields)
        {
            int? offset = null;
            foreach (var other in review.Options)
            {
                if (!other.Fields.TryGetValue(field, out string? otherValue) || value == otherValue) continue;
                int prefix = value.AsSpan().CommonPrefixLength(otherValue.AsSpan());
                offset = Math.Min(offset ?? prefix, prefix);
            }
            if (offset != null) changes.Add((field, Excerpt(value, offset)));
        }
        if (changes.Count == 0)
        {
            var first = option.Fields.FirstOrDefault(f => f.Key != LibraryField.Name && !string.IsNullOrWhiteSpace(f.Value));
            if (first.Value != null) changes.Add((first.Key, Excerpt(first.Value, null)));
        }
        foreach (var (field, value) in changes)
        {
            var label = Label(Get(field.ToString()), "Muted", 13, FontWeight.SemiBold);
            if (body.Children.Count > 0) label.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(label);
            var content = Label(value.Length == 0 ? "—" : value, "OnSurface", 15);
            content.MaxLines = 4;
            content.TextTrimming = TextTrimming.CharacterEllipsis;
            body.Children.Add(content);
        }
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Surface"));
        if (!_reduced) card.Transitions = [new BrushTransition { Property = Border.BorderBrushProperty,
            Duration = TimeSpan.FromMilliseconds(200), Easing = MotionClock.Standard }];
        IDisposable? stroke = null;
        void Paint(bool active)
        {
            stroke?.Dispose();
            stroke = card.Bind(Border.BorderBrushProperty, card.GetResourceObservable(active ? "Primary" : "Surface"));
        }
        Paint(false);
        versions.Add(card);
        cards.Children.Add(card);
        if (single) return;
        var radio = new MaterialRadioButton
        {
            Name = "LibraryVersion" + index, GroupName = "library-versions",
            Content = Label(source, "OnSurface", 14, FontWeight.SemiBold), Padding = new Thickness(8, 10)
        };
        AutomationProperties.SetName(radio, source + " " + option.Name);
        top.Children.Insert(0, radio);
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
            if (editing || (selected?.Name != null) != (option.Name != null)) transition.BeginChange();
            selected = option;
            editing = false;
            rename.Text = "";
            Validate();
        };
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
        transition.BeginChange();
        if (!details) previousOffset = scroll.Offset;
        details = versions.Count != 0;
        Heading.Text = Get(title);
        if (navigation != null) navigation.IsVisible = false;
        Section.Children.Clear();
        scroll.Offset = default;
        Footer.Children.Clear();
        var back = details ? ActionButton("Back", "BackLibrary", ShowCompare)
            : ActionButton("Cancel", "CancelLibrary", () => Dismiss());
        Footer.Children.Add(back);
        back.Focus();
    }

    private void ConfirmRemoval(LibraryOption option)
    {
        ShowDetail(option.Clear ? "Clear Active Memory on Both Devices?" : "Delete on Both Devices?");
        foreach (var name in review.Options.Select(o => o.Name).OfType<string>().Distinct())
            Section.Children.Add(Label(name, "OnSurface", 16, FontWeight.SemiBold));
        Section.Children.Add(Label(Get(option.Clear ? "Clear Active Memory on both devices" : "Delete on both devices"), "Error"));
        var confirm = ActionButton(option.Clear ? "Clear" : "Delete", "ConfirmLibraryRemoval", () =>
        {
            // A second click during the morph must not confirm a destructive action.
            if (transition.IsTransitioning) return;
            Choice = option;
            Dismiss("save");
        });
        confirm.Padding = new Thickness(24, 0);
        confirm.Bind(Button.BackgroundProperty, confirm.GetResourceObservable("Error"));
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("OnError"));
        Footer.Children.Add(confirm);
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
