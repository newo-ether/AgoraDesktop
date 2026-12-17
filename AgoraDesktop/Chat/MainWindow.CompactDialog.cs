using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

internal sealed record CompactOptions(OpenAiChatConfiguration Configuration, int Retain, string Prompt, bool Preserve);

public partial class MainWindow
{
    private async Task<CompactOptions?> CompactDialogAsync(OpenAiChatConfiguration configuration)
    {
        var settings = _runtime.Settings.Read().Element;
        string Read(string key, string fallback) => settings.TryGetProperty(key, out var value) ? value.GetString() ?? fallback : fallback;
        bool preserve = _runtime.ReadContextOptions().PreserveSystemPrompt;
        string model = preserve ? configuration.Model : Read("contextCompactModel", configuration.Model);
        var models = _runtime.ReadChatModels(null).Choices.Select(m => m.Reference.Prefixed)
            .Prepend(configuration.Model).Distinct(StringComparer.Ordinal).ToArray();
        var names = _runtime.ReadModelNames();
        var dialog = new WebPageDialog("Compact context", ReducedMotion);
        var fields = new StackPanel { Spacing = 12 };
        var viewport = new ScrollViewer { Content = fields, MaxHeight = Math.Max(0, ClientSize.Height - 230),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var modelText = new TextBlock { Text = names.Label(model), FontSize = 13, LineHeight = 19, LetterSpacing = .25,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Normal };
        var arrow = ChatIcon("M7 10l5 5 5-5z", 24);
        arrow.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var modelBody = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,24") };
        modelBody.Children.Add(modelText); Grid.SetColumn(arrow, 2); modelBody.Children.Add(arrow);
        var modelButton = new Button { Name = "CompactModel", Content = modelBody, Classes = { "preview" }, MinHeight = 56,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(16, 0, 12, 0), CornerRadius = new CornerRadius(16) };
        WebMoreMenu? modelMenu = null;
        WebOutlinedField? modelField = null;
        modelButton.Click += (_, _) =>
        {
            if (modelMenu is not null) { modelMenu.Close(); return; }
            dialog.CanDismiss = false; modelField!.SetExpanded(true);
            arrow.RenderTransform = new RotateTransform(180);
            modelMenu = new WebMoreMenu(modelButton, models.Select(id => new WebMenuItem("CompactModelChoice", names.Label(id), "", () => { model = id; modelText.Text = names.Label(id); })),
                ReducedMotion, action =>
                {
                    if (modelMenu is not null) Shell.Children.Remove(modelMenu);
                    modelMenu = null; dialog.CanDismiss = true; modelField.SetExpanded(false); arrow.RenderTransform = null;
                    action?.Invoke(); modelButton.Focus();
                }, matchAnchorWidth: true) { ZIndex = 40 };
            Grid.SetRow(modelMenu, 1);
            Shell.Children.Add(modelMenu);
        };
        modelField = new WebOutlinedField("Compact Model", modelButton);
        fields.Children.Add(modelField);
        if (preserve)
        {
            modelButton.IsEnabled = false;
            fields.Children.Add(ArchiveText(UiText.Get("Uses the conversation model while Preserve Context is on")));
        }
        var prompt = new TextBox { Name = "CompactPrompt", Classes = { "preview" }, Text = Read("contextCompactPrompt", "Summarize the older conversation accurately for later continuation."),
            FontSize = 13, FontWeight = FontWeight.Normal, LineHeight = 19, LetterSpacing = .25, Padding = new Thickness(16), AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 91, MaxHeight = 167, VerticalContentAlignment = VerticalAlignment.Top };
        void MeasureDialogWidth()
        {
            var intrinsic = new TextBlock { Text = prompt.Text, FontFamily = FontFamily, FontSize = 13,
                FontWeight = FontWeight.Normal, LineHeight = 19, LetterSpacing = .25, TextWrapping = TextWrapping.NoWrap };
            intrinsic.Measure(Size.Infinity);
            dialog.PreferredWidth = Math.Clamp(intrinsic.TextLayout.Width + 34 + 48, 480, 560);
        }
        MeasureDialogWidth();
        prompt.TextChanging += (_, _) => MeasureDialogWidth();
        fields.Children.Add(new WebOutlinedField("Compact Prompt", prompt));
        var retain = new TextBox { Name = "CompactRetain", Classes = { "preview" }, FontSize = 13, LineHeight = 19, LetterSpacing = .25,
            Padding = new Thickness(16), MinHeight = 56,
            Text = (settings.TryGetProperty("contextCompactRetainCount", out var count) ? count.GetInt32() : 8).ToString(CultureInfo.InvariantCulture) };
        retain.TextChanging += (_, _) =>
        {
            string digits = new((retain.Text ?? "").Where(character => character is >= '0' and <= '9').ToArray());
            if (retain.Text != digits) retain.Text = digits;
        };
        fields.Children.Add(new WebOutlinedField("Recent Messages to Keep", retain));
        var error = new TextBlock { Name = "CompactError", FontSize = 13, LineHeight = 19, LetterSpacing = .25,
            TextWrapping = TextWrapping.Wrap, IsVisible = false };
        error.Bind(ForegroundProperty, this.GetResourceObservable("Error")); fields.Children.Add(error);
        prompt.TextChanging += (_, _) => error.IsVisible = false;
        retain.TextChanging += (_, _) => error.IsVisible = false;
        var cancel = PageDialogAction("Cancel", "CancelCompact");
        var compact = PageDialogAction("Compact", "StartCompact");
        cancel.Click += (_, _) => dialog.Dismiss();
        CompactOptions? result = null;
        compact.Click += (_, _) =>
        {
            string? failure = !models.Contains(model) ? "Select an available model" : string.IsNullOrWhiteSpace(prompt.Text)
                ? "Prompt cannot be empty" : !int.TryParse(retain.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "Enter a valid retained message count" : null;
            if (failure is not null) { error.Text = failure; error.IsVisible = true; return; }
            try
            {
                var selected = _runtime.CompactConfiguration(configuration, model, preserve);
                int keep = int.Parse(retain.Text!, CultureInfo.InvariantCulture);
                _runtime.Settings.Update(root => { if (!preserve) root["contextCompactModel"] = model == configuration.Model ? null : model; root["contextCompactPrompt"] = prompt.Text; root["contextCompactRetainCount"] = keep; });
                result = new CompactOptions(selected, keep, prompt.Text!, preserve);
                dialog.Dismiss("compact");
            }
            catch (Exception failureException) { error.Text = failureException.Message; error.IsVisible = true; }
        };
        dialog.Section.Children.Add(viewport); dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(compact); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
        return result;
    }
}

// The label is painted over the outline, so focus changes never move the text or resize the field.
internal sealed class WebOutlinedField : Grid
{
    private readonly Border outline;
    private readonly TextBlock caption;
    private readonly Control field;
    private bool expanded;
    private bool invalid;

    public WebOutlinedField(string label, Control field, bool floating = false, double labelInset = 12)
    {
        this.field = field;
        Margin = new Thickness(0, 8, 0, 0);
        AutomationProperties.SetName(field, label);
        outline = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), IsHitTestVisible = false };
        MinHeight = field.MinHeight;
        if (field is not Button)
        {
            field.MinHeight = Math.Max(0, field.MinHeight - 2);
            if (double.IsFinite(field.MaxHeight)) field.MaxHeight = Math.Max(field.MinHeight, field.MaxHeight - 2);
            field.Margin = new Thickness(1);
        }
        caption = new TextBlock { Text = label, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Padding = new Thickness(4, 0) };
        var notch = new Border { IsVisible = label.Length != 0, Child = caption, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, -8, 0, 0), IsHitTestVisible = false, ZIndex = 1 };
        notch.Bind(BackgroundProperty, this.GetResourceObservable(field.Name == "PromptTitle" ? "Surface" : "SurfaceContainer"));
        Children.Add(field); Children.Add(outline); Children.Add(notch);
        var box = field as TextBox ?? (field as Grid)?.Children.OfType<TextBox>().FirstOrDefault();
        if (box is not null) box.BorderThickness = default;
        if (floating && box is not null)
        {
            void UpdateLabel()
            {
                bool up = box.IsKeyboardFocusWithin || !string.IsNullOrEmpty(box.Text);
                notch.VerticalAlignment = up ? VerticalAlignment.Top : VerticalAlignment.Center;
                notch.Margin = new Thickness(up ? 12 : labelInset, up ? -8 : 0, 0, 0);
                caption.FontSize = up ? 12 : 16;
                caption.LineHeight = up ? 16 : 24;
            }
            box.TextChanging += (_, _) => UpdateLabel();
            box.PropertyChanged += (_, args) => { if (args.Property == IsKeyboardFocusWithinProperty) UpdateLabel(); };
            UpdateLabel();
        }
        field.PropertyChanged += (_, args) => { if (args.Property == IsKeyboardFocusWithinProperty) Refresh(); };
        Refresh();
    }
    public void SetError(bool value)
    {
        if (invalid == value) return;
        invalid = value;
        Refresh();
    }
    public void SetExpanded(bool value) { expanded = value; Refresh(); }
    private void Refresh()
    {
        bool focused = expanded || field.IsKeyboardFocusWithin;
        outline.BorderThickness = new Thickness(focused ? 2 : 1);
        outline.Bind(Border.BorderBrushProperty, this.GetResourceObservable(invalid ? "Error" : focused ? "Primary" : "Outline"));
        caption.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(invalid ? "Error" : focused ? "Primary" : "Muted"));
    }
}
