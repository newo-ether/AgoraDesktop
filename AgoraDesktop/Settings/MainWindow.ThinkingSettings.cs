using System;
using System.Globalization;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private static string ThinkingOptionLabel(string value) => UiText.Get(value switch
    {
        "xhigh" => "xHigh",
        "ultrafast" => "Ultra Fast",
        _ => TitleWords(value)
    });

    private const string ThinkingSettingsIcon = "M9.75 21 Q8.475 21 7.55 20.1125 Q6.625 19.225 6.5 17.975 Q5 17.775 4 16.65 Q3 15.525 3 14 Q3 13.475 3.1375 12.9625 Q3.275 12.45 3.55 12 Q3.275 11.55 3.1375 11.05 Q3 10.55 3 10 Q3 8.475 4 7.3625 Q5 6.25 6.475 6.05 Q6.475 6.05 6.475 6.05 Q6.475 6.05 6.475 6.05 Q6.55 4.775 7.5 3.8875 Q8.45 3 9.75 3 Q10.4 3 10.9625 3.25 Q11.525 3.5 12 3.925 Q12.45 3.5 13.025 3.25 Q13.6 3 14.25 3 Q15.55 3 16.4875 3.875 Q17.425 4.75 17.5 6.025 Q17.5 6.025 17.5 6.025 Q17.5 6.025 17.5 6.025 Q18.975 6.225 19.9875 7.35 Q21 8.475 21 10 Q21 10.55 20.8625 11.05 Q20.725 11.55 20.45 12 Q20.725 12.45 20.8625 12.9625 Q21 13.475 21 14 Q21 15.55 19.9875 16.6625 Q18.975 17.775 17.475 17.975 Q17.35 19.225 16.4375 20.1125 Q15.525 21 14.25 21 Q13.625 21 13.0375 20.7625 Q12.45 20.525 12 20.1 Q11.525 20.525 10.95 20.7625 Q10.375 21 9.75 21 z M13 6.25 L13 17.75 Q13 18.275 13.3625 18.6375 Q13.725 19 14.25 19 Q14.75 19 15.1125 18.6 Q15.475 18.2 15.5 17.7 Q14.975 17.5 14.5375 17.1625 Q14.1 16.825 13.75 16.35 Q13.5 16 13.5625 15.6 Q13.625 15.2 13.975 14.95 Q14.325 14.7 14.725 14.7625 Q15.125 14.825 15.375 15.175 Q15.65 15.575 16.075 15.7875 Q16.5 16 17 16 Q17.825 16 18.4125 15.4125 Q19 14.825 19 14 Q19 13.875 18.9875 13.75 Q18.975 13.625 18.925 13.5 Q18.5 13.75 18.0125 13.875 Q17.525 14 17 14 Q16.575 14 16.2875 13.7125 Q16 13.425 16 13 Q16 12.575 16.2875 12.2875 Q16.575 12 17 12 Q17.825 12 18.4125 11.4125 Q19 10.825 19 10 Q19 9.175 18.4125 8.6 Q17.825 8.025 17 8 Q16.725 8.45 16.2875 8.7875 Q15.85 9.125 15.325 9.325 Q14.925 9.475 14.55 9.3 Q14.175 9.125 14.05 8.725 Q13.925 8.325 14.0875 7.95 Q14.25 7.575 14.65 7.45 Q15.025 7.325 15.2625 7 Q15.5 6.675 15.5 6.25 Q15.5 5.725 15.1375 5.3625 Q14.775 5 14.25 5 Q13.725 5 13.3625 5.3625 Q13 5.725 13 6.25 z M11 17.75 L11 6.25 Q11 5.725 10.6375 5.3625 Q10.275 5 9.75 5 Q9.225 5 8.8625 5.3625 Q8.5 5.725 8.5 6.25 Q8.5 6.65 8.725 6.9875 Q8.95 7.325 9.325 7.45 Q9.725 7.575 9.9 7.95 Q10.075 8.325 9.95 8.725 Q9.8 9.125 9.425 9.3 Q9.05 9.475 8.65 9.325 Q8.125 9.125 7.6875 8.7875 Q7.25 8.45 6.975 8 Q6.175 8.025 5.5875 8.6125 Q5 9.2 5 10 Q5 10.825 5.5875 11.4125 Q6.175 12 7 12 Q7.425 12 7.7125 12.2875 Q8 12.575 8 13 Q8 13.425 7.7125 13.7125 Q7.425 14 7 14 Q6.475 14 5.9875 13.875 Q5.5 13.75 5.075 13.5 Q5.025 13.625 5.0125 13.75 Q5 13.875 5 14 Q5 14.825 5.5875 15.4125 Q6.175 16 7 16 Q7.5 16 7.925 15.7875 Q8.35 15.575 8.625 15.175 Q8.875 14.825 9.275 14.7625 Q9.675 14.7 10.025 14.95 Q10.375 15.2 10.4375 15.6 Q10.5 16 10.25 16.35 Q9.9 16.825 9.45 17.175 Q9 17.525 8.475 17.725 Q8.5 18.225 8.875 18.6125 Q9.25 19 9.75 19 Q10.275 19 10.6375 18.6375 Q11 18.275 11 17.75 z";
    private const string ServiceTierSettingsIcon = RoundedIcons.Speed;

    private void AddGenerationControls(StackPanel body)
    {
        var options = _runtime.ReadThinkingOptions();
        bool advancedOpen = options.BudgetEnabled;
        bool Apply(Func<DesktopThinkingOptions, DesktopThinkingOptions> change)
        {
            try { _runtime.ConfigureThinking(change(_runtime.ReadThinkingOptions())); RefreshContextUsage(); return true; }
            catch (Exception error) { Notice(error.Message); RenderGenerationSettings(); return false; }
        }
        string ThinkingLabel() => !options.Enabled ? UiText.Get("Off") : options.BudgetEnabled ? UiText.Format("%1$d tokens", options.BudgetTokens) : ThinkingOptionLabel(options.Effort);
        DesktopSettingsSlider effort = null!, budget = null!, tier = null!;
        Avalonia.Controls.Primitives.ToggleButton thinking = null!, budgetSwitch = null!, service = null!;
        var effortValues = DesktopThinkingOptions.Efforts;
        effort = new DesktopSettingsSlider("SettingsThinkingEffort", "Thinking Effort", "Controls how thoroughly the model reasons before answering", ThinkingSettingsIcon,
            0, effortValues.Length - 1, Math.Max(0, Array.IndexOf(effortValues, options.Effort)), true, ReducedMotion,
            value => ThinkingOptionLabel(effortValues[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { Effort = effortValues[(int)Math.Round(value)] })) { options = _runtime.ReadThinkingOptions(); Update(); }
            });
        var presets = DesktopThinkingOptions.BudgetPresets;
        budget = new DesktopSettingsSlider("SettingsThinkingBudget", "Budget (tokens)", null, ThinkingSettingsIcon,
            0, presets.Length - 1, Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - options.BudgetTokens)), true, ReducedMotion,
            value => UiText.Format("%1$d tokens", presets[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { BudgetTokens = presets[(int)Math.Round(value)] })) { options = _runtime.ReadThinkingOptions(); Update(); }
            });
        budget.Padding = new Thickness(16, 32, 16, 0);
        effort.Padding = new Thickness(16, 16, 16, 8);
        var budgetReveal = new DesktopSettingsReveal(budget, options.BudgetEnabled, ReducedMotion) { Name = "SettingsThinkingBudgetReveal" };
        budgetSwitch = DesktopSettingsPage.Switch("SettingsThinkingBudgetEnabled", "Use Thinking Budget",
            "Thinking budget uses hidden output tokens before the visible answer. Higher values can improve hard tasks but may be slower and more expensive.", ThinkingSettingsIcon,
            () => options.BudgetEnabled, () =>
            {
                if (Apply(current => current with { BudgetEnabled = !current.BudgetEnabled, Enabled = current.Enabled || !current.BudgetEnabled })) { options = _runtime.ReadThinkingOptions(); budgetReveal.SetExpanded(options.BudgetEnabled); Update(); }
            });
        budgetSwitch.Padding = new Thickness(16, 8, 16, 0);
        var budgetLabels = (StackPanel)((Grid)budgetSwitch.Content!).Children[1];
        budgetLabels.Spacing = 4;
        var advancedBody = new StackPanel(); advancedBody.Children.Add(budgetSwitch); advancedBody.Children.Add(budgetReveal);
        var advancedReveal = new DesktopSettingsReveal(advancedBody, advancedOpen, ReducedMotion) { Name = "SettingsThinkingAdvancedReveal" };
        var arrowRotation = new RotateTransform(advancedOpen ? 180 : 0);
        if (!ReducedMotion) arrowRotation.Transitions = new Transitions { new DoubleTransition { Property = RotateTransform.AngleProperty, Duration = TimeSpan.FromMilliseconds(400), Easing = MotionClock.Standard } };
        var advancedLabel = new TextBlock { Text = UiText.Get(advancedOpen ? "Hide advanced" : "Advanced"), FontSize = 14, LineHeight = 20, VerticalAlignment = VerticalAlignment.Center };
        var advancedContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        advancedContent.Children.Add(advancedLabel);
        advancedContent.Children.Add(new WebIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse("M8.12 9.29 L12 13.17 L15.88 9.29 C16.27 8.9 16.9 8.9 17.29 9.29 C17.68 9.68 17.68 10.31 17.29 10.7 L12.7 15.29 C12.31 15.68 11.68 15.68 11.29 15.29 L6.7 10.7 C6.31 10.31 6.31 9.68 6.7 9.29 C7.09 8.91 7.73 8.9 8.12 9.29 z"), RenderTransform = arrowRotation, RenderTransformOrigin = RelativePoint.Center });
        var advanced = new MaterialButton { Name = "SettingsThinkingAdvanced", Classes = { "textAction" }, Content = advancedContent, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(20), Height = 48, Padding = new Thickness(12, 0), Margin = new Thickness(16, 0, 16, 0) };
        advanced.Bind(Button.ForegroundProperty, this.GetResourceObservable("Primary"));
        advanced.Click += (_, _) => { advancedOpen = !advancedOpen; advancedLabel.Text = UiText.Get(advancedOpen ? "Hide advanced" : "Advanced"); arrowRotation.Angle = advancedOpen ? 180 : 0; advancedReveal.SetExpanded(advancedOpen); };
        thinking = DesktopSettingsPage.Switch("SettingsThinkingEnabled", "Thinking", ThinkingLabel(), ThinkingSettingsIcon, () => options.Enabled, () =>
        {
            if (Apply(current => current with { Enabled = !current.Enabled })) { options = _runtime.ReadThinkingOptions(); Update(); }
        });
        var thinkingPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 16) }; thinkingPanel.Children.Add(effort); thinkingPanel.Children.Add(advanced); thinkingPanel.Children.Add(advancedReveal);
        var thinkingSurface = new Border { Child = thinkingPanel, ClipToBounds = true }; thinkingSurface.Bind(BackgroundProperty, this.GetResourceObservable("Tonal1"));
        var replay = DesktopSettingsPage.Switch("ReplayReasoning", "Replay Reasoning in History",
            "Send reasoning_content on every assistant message; models that require the field accept an empty value",
            ThinkingSettingsIcon, () => _runtime.ReplayReasoning, () =>
            {
                try
                {
                    var next = !_runtime.ReplayReasoning;
                    _runtime.Settings.Update(root => root["replayReasoningInHistory"] = next);
                    RefreshContextUsage();
                }
                catch (Exception error) { Notice(error.Message); }
            }, independentSwitch: true);
        body.Children.Add(DesktopSettingsPage.Group("Default Thinking", thinking, thinkingSurface, replay));
        var tiers = DesktopThinkingOptions.ServiceTiers;
        tier = new DesktopSettingsSlider("SettingsServiceTier", "Service Tier", "Controls latency and processing priority for OpenAI-protocol requests.", ServiceTierSettingsIcon,
            0, tiers.Length - 1, Array.IndexOf(tiers, options.ServiceTier), true, ReducedMotion, value => ThinkingOptionLabel(tiers[(int)Math.Round(value)]), value =>
            {
                if (Apply(current => current with { ServiceTier = tiers[(int)Math.Round(value)] })) { options = _runtime.ReadThinkingOptions(); Update(); }
            });
        service = DesktopSettingsPage.Switch("SettingsServiceTierEnabled", "Service Tier", options.ServiceTierEnabled ? ThinkingOptionLabel(options.ServiceTier) : "Off", ServiceTierSettingsIcon,
            () => options.ServiceTierEnabled, () =>
            {
                if (Apply(current => current with { ServiceTierEnabled = !current.ServiceTierEnabled })) { options = _runtime.ReadThinkingOptions(); Update(); }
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
