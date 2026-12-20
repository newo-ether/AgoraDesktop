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
        var options = _runtime.ReadContextOptions();
        bool preserve = options.PreserveSystemPrompt;
        string model = preserve ? configuration.Model : options.Model ?? configuration.Model;
        var models = _runtime.ReadChatModels(null).Choices.Select(m => m.Reference.Prefixed)
            .Prepend(configuration.Model).Distinct(StringComparer.Ordinal).ToArray();
        var names = _runtime.ReadModelNames();
        var dialog = new WebPageDialog(UiText.Get("Compact context"), ReducedMotion);
        var fields = new StackPanel { Spacing = 12 };
        var viewport = new ScrollViewer { Content = fields, MaxHeight = Math.Max(0, ClientSize.Height - 230),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var modelText = new TextBlock { Text = names.Label(model), FontSize = 16, LineHeight = 23, LetterSpacing = .5,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Normal };
        var arrow = ChatIcon("M7 10l5 5 5-5z", 24);
        arrow.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable(preserve ? "OnSurface" : "Muted"));
        var modelBody = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,24") };
        modelBody.Children.Add(modelText); Grid.SetColumn(arrow, 2); modelBody.Children.Add(arrow);
        var modelButton = new MaterialButton { Name = "CompactModel", Content = modelBody, MinHeight = 56,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(16, 0, 12, 0), CornerRadius = new CornerRadius(16) };
        WebMoreMenu? modelMenu = null;
        WebOutlinedField? modelField = null;
        modelButton.Click += (_, _) =>
        {
            if (modelMenu is not null) { modelMenu.Close(); return; }
            dialog.CanDismiss = false; modelField!.SetExpanded(true);
            arrow.RenderTransform = new RotateTransform(180);
            modelMenu = new WebMoreMenu(modelButton, models.Select(id => MaterialModelChoice.MenuItem(names, id, "CompactModelChoice", () => { model = id; modelText.Text = names.Label(id); })),
                ReducedMotion, action =>
                {
                    if (modelMenu is not null) Shell.Children.Remove(modelMenu);
                    modelMenu = null; dialog.CanDismiss = true; modelField.SetExpanded(false); arrow.RenderTransform = null;
                    action?.Invoke(); modelButton.Focus();
                }, matchAnchorWidth: true) { ZIndex = 40 };
            Grid.SetRow(modelMenu, 1);
            Shell.Children.Add(modelMenu);
        };
        modelField = new WebOutlinedField(UiText.Get("Compact Model"), modelButton);
        var modelSection = new StackPanel { Spacing = 4, Children = { modelField } };
        fields.Children.Add(modelSection);
        if (preserve)
        {
            modelButton.IsEnabled = false;
            var hint = new TextBlock { Text = UiText.Get("Uses the conversation model while Preserve Context is on"),
                FontSize = 11, LineHeight = 16, LetterSpacing = .4, Margin = new Thickness(16, 0),
                TextWrapping = TextWrapping.Wrap };
            hint.Bind(TextBlock.ForegroundProperty, hint.GetResourceObservable("DisabledInk"));
            modelSection.Children.Add(hint);
        }
        var prompt = new MaterialPlainTextField { Name = "CompactPrompt", Text = options.Prompt,
            FontSize = 16, FontWeight = FontWeight.Normal, LineHeight = 23, LetterSpacing = .5, Padding = new Thickness(16), AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 103, MaxHeight = 195, VerticalContentAlignment = VerticalAlignment.Top };
        void MeasureDialogWidth()
        {
            var intrinsic = new TextBlock { Text = prompt.Text, FontFamily = FontFamily, FontSize = 16,
                FontWeight = FontWeight.Normal, LineHeight = 23, LetterSpacing = .5, TextWrapping = TextWrapping.NoWrap };
            intrinsic.Measure(Size.Infinity);
            dialog.PreferredWidth = Math.Clamp(intrinsic.TextLayout.Width + 34 + 48, 480, 560);
        }
        MeasureDialogWidth();
        prompt.TextChanging += (_, _) => MeasureDialogWidth();
        fields.Children.Add(new WebOutlinedField(UiText.Get("Compact Prompt"), prompt));
        var retain = new MaterialPlainTextField { Name = "CompactRetain", FontSize = 16, LineHeight = 23, LetterSpacing = .5,
            Padding = new Thickness(16), MinHeight = 56,
            Text = options.RetainCount.ToString(CultureInfo.InvariantCulture) };
        retain.TextChanging += (_, _) =>
        {
            string digits = new((retain.Text ?? "").Where(character => character is >= '0' and <= '9').ToArray());
            if (retain.Text != digits) retain.Text = digits;
        };
        fields.Children.Add(new WebOutlinedField(UiText.Get("Recent Messages to Keep"), retain));
        var error = new TextBlock { Name = "CompactError", FontSize = 13, LineHeight = 19, LetterSpacing = .25,
            TextWrapping = TextWrapping.Wrap, IsVisible = false };
        error.Bind(ForegroundProperty, this.GetResourceObservable("Error")); fields.Children.Add(error);
        prompt.TextChanging += (_, _) => error.IsVisible = false;
        retain.TextChanging += (_, _) => error.IsVisible = false;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelCompact");
        var compact = MaterialControls.DialogAction("Context Compact", "StartCompact");
        cancel.Click += (_, _) => dialog.Dismiss();
        CompactOptions? result = null;
        compact.Click += (_, _) =>
        {
            string? failure = !models.Contains(model) ? "Select an available model" : string.IsNullOrWhiteSpace(prompt.Text)
                ? "Prompt cannot be empty" : !int.TryParse(retain.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "Enter a valid retained message count" : null;
            if (failure is not null) { error.Text = UiText.Get(failure); error.IsVisible = true; return; }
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
