using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Animation;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class DesktopPromptEditor
{
    internal static string VariableIcon(string key) => key switch
    {
        "time" => RoundedIcons.Schedule,
        "date" or "sent_date" => RoundedIcons.CalendarMonth,
        "sent_time" => RoundedIcons.History,
        "active_memory" => RoundedIcons.Memory,
        "memory_catalog" => RoundedIcons.Description,
        "skill_catalog" => RoundedIcons.Extension,
        "prompt" => RoundedIcons.TextFields,
        _ => RoundedIcons.Info
    };

    public DesktopSettingsPage Page { get; }
    private readonly JsonObject draft;
    private readonly PromptDocument[] documents;
    private static readonly string[] Fields = ["systemItems", "userItems", "assistantItems"];
    private static readonly string[] Descriptions = ["Defines the system message sent to the model.",
        "Defines the structure around each ordinary user message.", "Defines the structure around each ordinary assistant message."];
    private readonly string originalTitle;
    private readonly TextBox title;
    private readonly TextBlock description = new() { FontSize = 12, LineHeight = 16, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock error = new() { Name = "PromptEditorError", FontSize = 13, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly SelectableTextBlock preview = new() { Name = "PromptPreview", FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
    private readonly DesktopPillTabs tabs;
    private readonly Grid editorHost = new();
    private int projectionVersion;
    private TextBox input = null!;
    private PromptChipLayer chips = null!;
    private bool plain, updating;
    private readonly bool reduced;
    private int selected;
    private PromptDocument Document => documents[selected];
    public bool IsDirty => title.Text != originalTitle || documents.Any(d => d.Changed);

    public DesktopPromptEditor(JsonObjectPayload value, bool edit, bool reduced, Action back,
        Func<JsonObjectPayload, string?> save, Action<Button, MaterialMenuItem[]> menu)
    {
        this.reduced = reduced;
        draft = JsonNode.Parse(value.Json)!.AsObject();
        documents = Fields.Select((field,i) => new PromptDocument(draft[field]!.AsArray(), i)).ToArray();
        originalTitle = draft["title"]!.GetValue<string>();
        Page = new DesktopSettingsPage(edit ? UiText.Get("Edit System Prompt") : UiText.Get("Add System Prompt"), back, () => reduced);
        var body = Page.Body;
        body.Spacing = 0;
        title = new MaterialPlainTextField { Name = "PromptTitle", Text = originalTitle, FontSize = 16,
            LineHeight = 24, Padding = new Thickness(15), MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
        title.TextChanging += (_, _) => error.IsVisible = false;
        body.Children.Add(new MaterialOutlinedField(UiText.Get("Title (e.g. Translator)"), title, floating: true));
        tabs = new DesktopPillTabs([UiText.Get("System"), UiText.Get("User"), UiText.Get("Assistant")], "PromptTab", reduced, SelectTab) { Margin = new Thickness(0,16,0,12) };
        body.Children.Add(tabs);
        description.Bind(TextBlock.ForegroundProperty, Page.GetResourceObservable("Muted"));
        body.Children.Add(description);
        var actions = new WrapPanel { Margin = new Thickness(0,12,0,4) };
        Button Pill(string name, string text, string icon)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(icon), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = text, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Medium });
            var button = new MaterialButton { Name = name, Content = row, Height = 44, MinHeight = 0,
                Margin = new Thickness(0,0,6,6), CornerRadius = new CornerRadius(22), Padding = new Thickness(10,0) };
            AutomationProperties.SetName(button,text);
            actions.Children.Add(button);
            return button;
        }
        var insert = Pill("PromptInsert", UiText.Get("Add Variable"), RoundedIcons.Add);
        insert.Bind(Button.BackgroundProperty, Page.GetResourceObservable("Selection"));
        insert.Bind(Button.ForegroundProperty, Page.GetResourceObservable("OnSelection"));
        insert.Click += (_, _) =>
        {
            RememberSelection();
            var doc = Document;
            menu(insert, doc.Available.Select(key => new MaterialMenuItem("PromptVariable_"+key, doc.Label(key), VariableIcon(key), () =>
            {
                if (doc != Document) return;
                doc.Replace(Math.Min(doc.Start,doc.End), Math.Max(doc.Start,doc.End), "{{"+key+"}}");
                RefreshField(); input.Focus();
            }, PrimaryIcon: true)).ToArray());
        };
        var plainButton = new MaterialSelectionPill(UiText.Get("Plain Text"), reduced)
        {
            Name = "PromptPlain", Margin = new Thickness(0, 0, 6, 6)
        };
        plainButton.Click += (_, _) => TogglePlain(plainButton);
        actions.Children.Add(plainButton);
        body.Children.Add(actions);
        body.Children.Add(editorHost);
        error.Bind(TextBlock.ForegroundProperty, Page.GetResourceObservable("Error"));
        body.Children.Add(error);
        body.Children.Add(new TextBlock { Text = UiText.Get("Preview Version"), FontSize = 14, LineHeight = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(0,12,0,6) });
        var surface = new Border { Child = preview, Padding = new Thickness(16), CornerRadius = new CornerRadius(16) };
        surface.Bind(Border.BackgroundProperty, Page.GetResourceObservable("SurfaceContainer")); body.Children.Add(surface);
        var accept = SettingsControls.Action(RoundedIcons.Save, UiText.Get("Save"));
        accept.Name = "SavePromptEditor";
        accept.Click += (_, _) =>
        {
            int invalid = Array.FindIndex(documents,d => !d.Valid);
            if (invalid >= 0) { SelectTab(invalid); input.Focus(); return; }
            if (string.IsNullOrWhiteSpace(title.Text)) { ShowError(UiText.Get("A title is required")); title.Focus(); return; }
            var desired = draft.DeepClone().AsObject();
            desired["title"] = title.Text;
            for (int i=0; i<Fields.Length; i++)
                if (documents[i].Changed) desired[Fields[i]] = documents[i].Items();
            if (save(new(desired.ToJsonString())) is { } failure) ShowError(failure);
        };
        Page.HeaderActions.Children.Add(accept);
        SelectTab(0);
    }

    private void ShowError(string message) { error.Text = message; error.IsVisible = true; error.BringIntoView(); }

    private void RememberSelection()
    {
        if (input is null) return;
        Document.Start = Document.Map(input.SelectionStart,true);
        Document.End = Document.Map(input.SelectionEnd,true);
    }

    private void SelectTab(int index)
    {
        bool animate = input is not null && index != selected;
        RememberSelection();
        selected = index;
        tabs.Select(index);
        description.Text = UiText.Get(Descriptions[index]);
        BuildField();
        if (!animate) return;
        var content = (Grid)editorHost.Children[0];
        content.RenderTransform = new ScaleTransform(1,1);
        var motion = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(220), Easing = MotionClock.Standard,
            Children = { Frame(0, reduced ? 1 : .92), Frame(1,1) }
        };
        _ = motion.RunAsync(content);

        static KeyFrame Frame(double position, double scale) => new()
        {
            Cue = new Cue(position), Setters =
            {
                new Avalonia.Styling.Setter(Visual.OpacityProperty, position),
                new Avalonia.Styling.Setter(ScaleTransform.ScaleXProperty, scale),
                new Avalonia.Styling.Setter(ScaleTransform.ScaleYProperty, scale)
            }
        };
    }

    private void TogglePlain(MaterialSelectionPill button)
    {
        RememberSelection();
        var scroll = input.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        var pageOffset = Page.Viewport.Offset;
        var offset = scroll?.Offset ?? default;
        // Anchor the first visible line to the source, even if labels wrap differently.
        int index = presenter?.TextLayout.HitTestPoint(new Point(0, offset.Y)).TextPosition ?? 0;
        int anchor = Document.Map(index, true, false);
        double inset = offset.Y - (presenter?.TextLayout.HitTestTextPosition(index).Y ?? 0);
        plain = !plain;
        button.SetSelected(plain);
        RefreshField();
        int version = projectionVersion;
        // TextBox queues a caret reveal when its text changes. Restore after layout.
        Dispatcher.UIThread.Post(() =>
        {
            if (version != projectionVersion) return;
            if (scroll != null && presenter != null)
            {
                int start = Document.Map(anchor, false, false);
                double y = presenter.TextLayout.HitTestTextPosition(start).Y;
                scroll.Offset = new Vector(offset.X, y + inset);
            }
            Page.Viewport.Offset = pageOffset;
        }, DispatcherPriority.Loaded);
    }

    private void BuildField()
    {
        editorHost.Children.Clear();
        input = new MaterialTextField { Name = "PromptDocument", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontSize = 14, LineHeight = 20, Padding = new Thickness(15), MinHeight = 160, MaxHeight = 420, VerticalContentAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(input, UiText.Get(Descriptions[selected]));
        chips = new PromptChipLayer(input, Document);
        editorHost.Children.Add(new Grid { Children = { input, chips } });
        input.CopyingToClipboard += CopySource;
        input.CuttingToClipboard += CopySource;
        RefreshField();
        input.TextChanging += (sender, _) =>
        {
            if (updating || sender != input) return;
            string text = input.Text ?? "";
            projectionVersion++;
            Document.Edit(text,plain);
            if (text != Document.Project(plain)) RefreshField();
            else UpdatePreview();
        };
        input.AddHandler(InputElement.PointerWheelChangedEvent, (_,e) => e.Handled = true, Avalonia.Interactivity.RoutingStrategies.Bubble, true);
    }

    // A user's Copy/Cut must transfer the editable markers, not their visual labels.
    private async void CopySource(object? sender, RoutedEventArgs e)
    {
        if (plain || sender != input || input.SelectionStart == input.SelectionEnd ||
            TopLevel.GetTopLevel(input)?.Clipboard is not { } clipboard) return;
        e.Handled = true;
        var doc = Document;
        var source = doc.Text;
        int start = doc.Map(Math.Min(input.SelectionStart,input.SelectionEnd),true,false);
        int end = doc.Map(Math.Max(input.SelectionStart,input.SelectionEnd),true,true);
        try
        {
            await clipboard.SetTextAsync(source[start..end]);
            if (e.RoutedEvent == TextBox.CuttingToClipboardEvent && sender == input && doc.Text == source)
            {
                doc.Replace(start,end,"");
                RefreshField();
            }
        }
        catch (Exception) { ShowError(UiText.Get("Could not copy to the clipboard.")); }
    }

    private void RefreshField()
    {
        projectionVersion++;
        updating = true;
        try
        {
            input.Text = Document.Project(plain);
            input.CaretIndex = Document.Map(Document.End,false);
            input.SelectionStart = Document.Map(Document.Start,false);
            input.SelectionEnd = Document.Map(Document.End,false);
            UpdatePreview();
        }
        finally { updating = false; }
    }

    private void UpdatePreview()
    {
        chips.InvalidateVisual();
        error.IsVisible = !Document.Valid;
        error.Text = UiText.Get("Keep exactly one {{prompt}} in this template.");
        preview.Text = string.Concat(Document.Items().OfType<JsonObject>().Select(item =>
        {
            var key = item["value"]!.GetValue<string>();
            if (item["type"]!.GetValue<string>() == "CUSTOM") return key;
            return key switch
            {
                "time" => "14:30:00", "date" => "2026-05-10", "sent_time" => "10:05:00", "sent_date" => "2026-05-09 Sat",
                "active_memory" => "[Example memory content]", "memory_catalog" => "- example.md: Example memory description",
                "skill_catalog" => "- example.md: Example skill description", "current_model_id" or "message_model_id" or "model_id" => "gpt-4.1",
                _ => "["+Document.Label(key)+"]"
            };
        }));
    }
}
