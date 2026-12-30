using System;
using System.Globalization;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class CompactDialog : MaterialPageDialog
{
    public CompactDialog(ISettingsSurface surface, Panel shell, IContextSettings settings,
        string conversationModel, Action<DesktopContextOptions> confirm)
        : base(UiText.Get("Compact context"), surface.ReducedMotion)
    {
        var options = settings.ReadContextOptions();
        bool preserve = options.PreserveSystemPrompt;
        string model = preserve ? conversationModel : options.Model ?? conversationModel;
        var models = settings.ReadChoices().Select(m => m.Reference.Prefixed)
            .Prepend(conversationModel).Distinct(StringComparer.Ordinal).ToArray();
        var names = settings.ReadModelNames();
        bool Active() => !IsClosing && !surface.Closing && this.IsAttachedToVisualTree();
        var fields = new StackPanel { Spacing = 12 };
        var viewport = new ScrollViewer { Content = fields, MaxHeight = Math.Max(0, surface.ClientHeight - 230),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var modelText = new TextBlock { Text = names.Label(model), FontSize = 16, LineHeight = 23, LetterSpacing = .5,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Normal };
        var arrow = new MaterialIcon { Data = StreamGeometry.Parse("M7 10l5 5 5-5z"), Width = 24, Height = 24, Viewport = 24 };
        arrow.Bind(MaterialIcon.ForegroundProperty, this.GetResourceObservable(preserve ? "OnSurface" : "Muted"));
        var modelBody = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,24") };
        modelBody.Children.Add(modelText); Grid.SetColumn(arrow, 2); modelBody.Children.Add(arrow);
        var modelButton = new MaterialButton { Name = "CompactModel", Content = modelBody, MinHeight = 56,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(16, 0, 12, 0), CornerRadius = new CornerRadius(16) };
        MaterialMoreMenu? modelMenu = null;
        var modelField = new MaterialOutlinedField(UiText.Get("Compact Model"), modelButton);
        DetachedFromVisualTree += (_, _) =>
        {
            if (modelMenu != null) shell.Children.Remove(modelMenu);
            modelMenu = null;
        };
        modelButton.Click += (_, _) =>
        {
            if (!Active() || preserve) return;
            if (modelMenu is not null) { modelMenu.Close(); return; }
            CanDismiss = false;
            modelField.SetExpanded(true);
            arrow.RenderTransform = new RotateTransform(180);
            MaterialMoreMenu? menu = null;
            menu = new MaterialMoreMenu(modelButton, models.Select(id =>
                MaterialModelChoice.MenuItem(names, id, "CompactModelChoice", () =>
                {
                    model = id;
                    modelText.Text = names.Label(id);
                })), _reduced, action =>
                {
                    if (modelMenu != menu || menu == null) return;
                    modelMenu = null;
                    shell.Children.Remove(menu);
                    CanDismiss = true;
                    modelField.SetExpanded(false);
                    arrow.RenderTransform = null;
                    if (!Active()) return;
                    action?.Invoke();
                    modelButton.Focus();
                }, matchAnchorWidth: true) { ZIndex = 40 };
            Grid.SetRow(menu, 1);
            modelMenu = menu;
            shell.Children.Add(menu);
        };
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
            var intrinsic = new TextBlock { Text = prompt.Text, FontFamily = prompt.FontFamily, FontSize = 16,
                FontWeight = FontWeight.Normal, LineHeight = 23, LetterSpacing = .5, TextWrapping = TextWrapping.NoWrap };
            intrinsic.Measure(Size.Infinity);
            PreferredWidth = Math.Clamp(intrinsic.TextLayout.Width + 34 + 48, 480, 560);
        }
        MeasureDialogWidth();
        prompt.TextChanging += (_, _) => MeasureDialogWidth();
        fields.Children.Add(new MaterialOutlinedField(UiText.Get("Compact Prompt"), prompt));
        var retain = new MaterialPlainTextField { Name = "CompactRetain", FontSize = 16, LineHeight = 23, LetterSpacing = .5,
            Padding = new Thickness(16), MinHeight = 56,
            Text = options.RetainCount.ToString(CultureInfo.InvariantCulture) };
        retain.TextChanging += (_, _) =>
        {
            string digits = new((retain.Text ?? "").Where(character => character is >= '0' and <= '9').ToArray());
            if (retain.Text != digits) retain.Text = digits;
        };
        fields.Children.Add(new MaterialOutlinedField(UiText.Get("Recent Messages to Keep"), retain));
        var error = new TextBlock { Name = "CompactError", FontSize = 13, LineHeight = 19, LetterSpacing = .25,
            TextWrapping = TextWrapping.Wrap, IsVisible = false };
        error.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Error")); fields.Children.Add(error);
        prompt.TextChanging += (_, _) => error.IsVisible = false;
        retain.TextChanging += (_, _) => error.IsVisible = false;
        var cancel = MaterialControls.DialogAction("Cancel", "CancelCompact");
        var compact = MaterialControls.DialogAction("Context Compact", "StartCompact");
        cancel.Click += (_, _) => Dismiss();
        compact.Click += (_, _) =>
        {
            if (!Active() || !CanDismiss) return;
            string? failure = !models.Contains(model) ? "Select an available model" : string.IsNullOrWhiteSpace(prompt.Text)
                ? "Prompt cannot be empty" : !int.TryParse(retain.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? "Enter a valid retained message count" : null;
            if (failure is not null) { error.Text = UiText.Get(failure); error.IsVisible = true; return; }
            try
            {
                int keep = int.Parse(retain.Text!, CultureInfo.InvariantCulture);
                confirm(options with { Model = model, RetainCount = keep, Prompt = prompt.Text! });
                Dismiss("compact");
            }
            catch (Exception failureException) { error.Text = failureException.Message; error.IsVisible = true; }
        };
        Section.Children.Add(viewport); Footer.Children.Add(cancel); Footer.Children.Add(compact); Section.Children.Add(Footer);
    }
}
