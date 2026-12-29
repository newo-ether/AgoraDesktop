using System;
using System.Globalization;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Agora.Storage;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

internal sealed class ThinkingControls(IThinkingSettings settings, DesktopSettingsStore preferences,
    IToolSettingsHost surface, DesktopSettingsPage page)
{
    private static string TitleWords(string value) => string.Join(" ", value.Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    public static string ThinkingOptionLabel(string value) => UiText.Get(value switch
    {
        "xhigh" => "xHigh",
        "ultrafast" => "Ultra Fast",
        _ => TitleWords(value)
    });


    public void Render(StackPanel body, Action redraw)
    {
        var options = settings.ReadThinkingOptions();
        bool advancedOpen = options.BudgetEnabled;
        bool Apply(Func<DesktopThinkingOptions, DesktopThinkingOptions> change)
        {
            if (!surface.IsCurrent(page)) return false;
            try { settings.ConfigureThinking(change(settings.ReadThinkingOptions())); surface.ToolsChanged(); return true; }
            catch (Exception error) { surface.Notice(error.Message); redraw(); return false; }
        }
        string ThinkingLabel() => !options.Enabled ? UiText.Get("Off") : options.BudgetEnabled ? UiText.Format("%1$d tokens", options.BudgetTokens) : ThinkingOptionLabel(options.Effort);
        DesktopSettingsSlider effort = null!, budget = null!, tier = null!;
        Avalonia.Controls.Primitives.ToggleButton thinking = null!, budgetSwitch = null!, service = null!;
        var effortValues = DesktopThinkingOptions.Efforts;
        effort = new DesktopSettingsSlider("SettingsThinkingEffort", "Thinking Effort", "Controls how thoroughly the model reasons before answering", ThinkingSettingsIcon,
            0, effortValues.Length - 1, Math.Max(0, Array.IndexOf(effortValues, options.Effort)), true, surface.ReducedMotion,
            value => ThinkingOptionLabel(effortValues[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { Effort = effortValues[(int)Math.Round(value)] })) { options = settings.ReadThinkingOptions(); Update(); }
            });
        var presets = DesktopThinkingOptions.BudgetPresets;
        budget = new DesktopSettingsSlider("SettingsThinkingBudget", "Budget (tokens)", null, ThinkingSettingsIcon,
            0, presets.Length - 1, Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - options.BudgetTokens)), true, surface.ReducedMotion,
            value => UiText.Format("%1$d tokens", presets[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { BudgetTokens = presets[(int)Math.Round(value)] })) { options = settings.ReadThinkingOptions(); Update(); }
            });
        budget.Padding = new Thickness(16, 32, 16, 0);
        effort.Padding = new Thickness(16, 16, 16, 8);
        var budgetReveal = new DesktopSettingsReveal(budget, options.BudgetEnabled, surface.ReducedMotion) { Name = "SettingsThinkingBudgetReveal" };
        budgetSwitch = DesktopSettingsPage.Switch("SettingsThinkingBudgetEnabled", "Use Thinking Budget",
            "Thinking budget uses hidden output tokens before the visible answer. Higher values can improve hard tasks but may be slower and more expensive.", ThinkingSettingsIcon,
            () => options.BudgetEnabled, () =>
            {
                if (Apply(current => current with { BudgetEnabled = !current.BudgetEnabled, Enabled = current.Enabled || !current.BudgetEnabled })) { options = settings.ReadThinkingOptions(); budgetReveal.SetExpanded(options.BudgetEnabled); Update(); }
            });
        budgetSwitch.Padding = new Thickness(16, 8, 16, 0);
        var budgetLabels = (StackPanel)((Grid)budgetSwitch.Content!).Children[1];
        budgetLabels.Spacing = 4;
        var advancedBody = new StackPanel(); advancedBody.Children.Add(budgetSwitch); advancedBody.Children.Add(budgetReveal);
        var advancedReveal = new DesktopSettingsReveal(advancedBody, advancedOpen, surface.ReducedMotion) { Name = "SettingsThinkingAdvancedReveal" };
        var arrowRotation = new RotateTransform(advancedOpen ? 180 : 0);
        if (!surface.ReducedMotion) arrowRotation.Transitions = new Transitions { new DoubleTransition { Property = RotateTransform.AngleProperty, Duration = TimeSpan.FromMilliseconds(400), Easing = MotionClock.Standard } };
        var advancedLabel = new TextBlock { Text = UiText.Get(advancedOpen ? "Hide advanced" : "Advanced"), FontSize = 14, LineHeight = 20, VerticalAlignment = VerticalAlignment.Center };
        var advancedContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        advancedContent.Children.Add(advancedLabel);
        advancedContent.Children.Add(new WebIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse("M8.12 9.29 L12 13.17 L15.88 9.29 C16.27 8.9 16.9 8.9 17.29 9.29 C17.68 9.68 17.68 10.31 17.29 10.7 L12.7 15.29 C12.31 15.68 11.68 15.68 11.29 15.29 L6.7 10.7 C6.31 10.31 6.31 9.68 6.7 9.29 C7.09 8.91 7.73 8.9 8.12 9.29 z"), RenderTransform = arrowRotation, RenderTransformOrigin = RelativePoint.Center });
        var advanced = new MaterialButton { Name = "SettingsThinkingAdvanced", Classes = { "textAction" }, Content = advancedContent, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(20), Height = 48, Padding = new Thickness(12, 0), Margin = new Thickness(16, 0, 16, 0) };
        advanced.Bind(Button.ForegroundProperty, page.GetResourceObservable("Primary"));
        advanced.Click += (_, _) => { advancedOpen = !advancedOpen; advancedLabel.Text = UiText.Get(advancedOpen ? "Hide advanced" : "Advanced"); arrowRotation.Angle = advancedOpen ? 180 : 0; advancedReveal.SetExpanded(advancedOpen); };
        thinking = DesktopSettingsPage.Switch("SettingsThinkingEnabled", "Thinking", ThinkingLabel(), ThinkingSettingsIcon, () => options.Enabled, () =>
        {
            if (Apply(current => current with { Enabled = !current.Enabled })) { options = settings.ReadThinkingOptions(); Update(); }
        });
        var thinkingPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 16) }; thinkingPanel.Children.Add(effort); thinkingPanel.Children.Add(advanced); thinkingPanel.Children.Add(advancedReveal);
        var thinkingSurface = new Border { Child = thinkingPanel, ClipToBounds = true }; thinkingSurface.Bind(Border.BackgroundProperty, page.GetResourceObservable("Tonal1"));
        var replay = DesktopSettingsPage.Switch("ReplayReasoning", "Replay Reasoning in History",
            "Send reasoning_content on every assistant message; models that require the field accept an empty value",
            ThinkingSettingsIcon, () => settings.ReplayReasoning, () =>
            {
                try
                {
                    if (!surface.IsCurrent(page)) return;
                    var next = !settings.ReplayReasoning;
                    preferences.Update(root => root["replayReasoningInHistory"] = next);
                    surface.ToolsChanged();
                }
                catch (Exception error) { surface.Notice(error.Message); }
            }, independentSwitch: true);
        body.Children.Add(DesktopSettingsPage.Group("Default Thinking", thinking, thinkingSurface, replay));
        var tiers = DesktopThinkingOptions.ServiceTiers;
        tier = new DesktopSettingsSlider("SettingsServiceTier", "Service Tier", "Controls latency and processing priority for OpenAI-protocol requests.", ServiceTierSettingsIcon,
            0, tiers.Length - 1, Array.IndexOf(tiers, options.ServiceTier), true, surface.ReducedMotion, value => ThinkingOptionLabel(tiers[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { ServiceTier = tiers[(int)Math.Round(value)] })) { options = settings.ReadThinkingOptions(); Update(); }
            });
        service = DesktopSettingsPage.Switch("SettingsServiceTierEnabled", "Service Tier", options.ServiceTierEnabled ? ThinkingOptionLabel(options.ServiceTier) : "Off", ServiceTierSettingsIcon,
            () => options.ServiceTierEnabled, () =>
            {
                if (Apply(current => current with { ServiceTierEnabled = !current.ServiceTierEnabled })) { options = settings.ReadThinkingOptions(); Update(); }
            });
        service.MinHeight = thinking.MinHeight = 80;
        body.Children.Add(DesktopSettingsPage.Group("Default Service Tier", service, tier));
        void Update()
        {
            effort.Input.IsEnabled = options.Enabled && !options.BudgetEnabled; effort.Opacity = effort.Input.IsEnabled ? 1 : .38;
            budget.Input.IsEnabled = options.Enabled; budget.Opacity = options.Enabled ? 1 : .38;
            budgetSwitch.IsEnabled = options.Enabled;
            tier.Input.IsEnabled = options.ServiceTierEnabled; tier.Child!.Opacity = options.ServiceTierEnabled ? 1 : .38;
            thinking.IsChecked = options.Enabled;
            budgetSwitch.IsChecked = options.BudgetEnabled;
            service.IsChecked = options.ServiceTierEnabled;
            void Summary(Button row, string text) => ((StackPanel)((Grid)row.Content!).Children[1]).Children.OfType<TextBlock>().Last().Text = UiText.Get(text);
            Summary(thinking, ThinkingLabel()); Summary(service, options.ServiceTierEnabled ? ThinkingOptionLabel(options.ServiceTier) : "Off");
        }
        Update();
    }
}
