using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task AdvancedSettingsAsync()
    {
        if (_pageDialog is not null || _graph?.Runs.Any(run => run.IsLive) == true) return;
        string id = _conversationId;
        var defaults = _runtime.ReadGenerationDefaults(_chatModels.Selected?.Reference);
        var draft = _runtime.ReadGenerationParameters(id);
        if (draft.ContextWindow is int stored) draft = draft with { ContextWindow = GenerationParameters.NormalizeContext(stored) };
        var dialog = new WebPageDialog(UiText.Get("Advanced Settings"), ReducedMotion);
        var fields = new StackPanel { Name = "AdvancedParameters", Spacing = 0 };
        var viewport = new ScrollViewer { Name = "AdvancedViewport", Content = fields,
            MaxHeight = Math.Max(0, ClientSize.Height - 230), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var error = new TextBlock { Name = "AdvancedError", FontSize = 13, LineHeight = 19, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        error.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        double? Read(GenerationParameters value, int index) => index switch
        {
            0 => value.ContextWindow, 1 => value.Temperature, 2 => value.MaxTokens, 3 => value.TopP,
            4 => value.FrequencyPenalty, _ => value.PresencePenalty
        };
        void Write(int index, double? value)
        {
            draft = index switch
            {
                0 => draft with { ContextWindow = (int?)value }, 1 => draft with { Temperature = value },
                2 => draft with { MaxTokens = (int?)value }, 3 => draft with { TopP = value },
                4 => draft with { FrequencyPenalty = value }, _ => draft with { PresencePenalty = value }
            };
        }
        Action[] refresh = new Action[6];
        string[] labels = [UiText.Get("Context Window"), UiText.Get("Temperature"), UiText.Get("Max Tokens"), UiText.Get("Top P"), UiText.Get("Frequency Penalty"), UiText.Get("Presence Penalty")];
        for (int index = 0; index < labels.Length; index++)
        {
            int field = index;
            string key = GenerationParameters.Fields[index];
            int[]? presets = index == 0 ? GenerationParameters.ContextPresets : index == 2 ? GenerationParameters.OutputPresets : null;
            var row = new StackPanel { Name = "AdvancedRow_" + key, Margin = new Thickness(0, 6) };
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto,8,Auto"), MinHeight = 15 };
            var label = new TextBlock { Text = labels[index], FontSize = 11, LineHeight = 15, FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var valueLabel = new TextBlock { Name = "AdvancedValue_" + key, FontSize = 11, LineHeight = 15, VerticalAlignment = VerticalAlignment.Center };
            var reset = new MaterialButton { Name = "AdvancedReset_" + key, Classes = { "textAction" }, Padding = new Thickness(0), MinHeight = 0,
                CornerRadius = new CornerRadius(0), Content = new TextBlock { Text = UiText.Get("Reset"), FontSize = 11, LineHeight = 15, FontWeight = FontWeight.Medium } };
            reset.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
            AutomationProperties.SetName(reset, UiText.Format("Reset %1$s", labels[index]));
            header.Children.Add(label); Grid.SetColumn(valueLabel, 2); header.Children.Add(valueLabel); Grid.SetColumn(reset, 4); header.Children.Add(reset);
            var slider = new WebRangeSlider(presets is not null, ReducedMotion) { Name = "AdvancedSlider_" + key,
                Minimum = presets is not null ? 0 : index is 1 or 3 ? 0 : -2,
                Maximum = presets is not null ? presets.Length - 1 : index == 3 ? 1 : 2 };
            AutomationProperties.SetName(slider, labels[index]);
            bool updating = false;
            refresh[index] = () =>
            {
                updating = true;
                var own = Read(draft, field);
                var value = own ?? Read(defaults, field);
                valueLabel.Text = value is null ? UiText.Get("Not specified") : field == 0 ? ContextUsage.CompactLabel((int)value)
                    : presets is not null ? value.Value.ToString("0", CultureInfo.InvariantCulture) : value.Value.ToString("F2", CultureInfo.InvariantCulture);
                valueLabel.FontWeight = own is null ? FontWeight.Normal : FontWeight.Bold;
                valueLabel.Bind(ForegroundProperty, this.GetResourceObservable(own is null ? "Muted" : "Primary"));
                reset.IsVisible = own is not null;
                double effective = value ?? (presets is not null ? 4096 : (slider.Minimum + slider.Maximum) / 2);
                slider.Value = presets is null ? effective : Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - effective));
                updating = false;
            };
            slider.ValueChanged += (_, _) => { if (!updating) { Write(field, presets is null ? slider.Value : presets[(int)Math.Round(slider.Value)]); refresh[field](); error.IsVisible = false; } };
            reset.Click += (_, _) => { Write(field, null); refresh[field](); error.IsVisible = false; };
            row.Children.Add(header); row.Children.Add(slider); fields.Children.Add(row); refresh[index]();
        }
        var resetAll = MaterialControls.DialogAction("Reset", "AdvancedResetAll");
        var cancel = MaterialControls.DialogAction("Cancel", "CancelAdvanced");
        var save = MaterialControls.DialogAction("Save", "SaveAdvanced");
        resetAll.Click += (_, _) => { draft = new(); foreach (var update in refresh) update(); error.IsVisible = false; };
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss) return;
            dialog.CanDismiss = false; fields.IsEnabled = resetAll.IsEnabled = cancel.IsEnabled = save.IsEnabled = false;
            try
            {
                await _runtime.SetGenerationParametersAsync(id, draft);
                dialog.CanDismiss = true; dialog.Dismiss("save");
            }
            catch (Exception failure)
            {
                error.Text = failure.Message; error.IsVisible = true;
                dialog.CanDismiss = true; fields.IsEnabled = resetAll.IsEnabled = cancel.IsEnabled = save.IsEnabled = true;
            }
        };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 24, 0, 0) };
        resetAll.HorizontalAlignment = HorizontalAlignment.Left; footer.Children.Add(resetAll);
        dialog.Footer.Margin = new Thickness(0); Grid.SetColumn(dialog.Footer, 1);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); footer.Children.Add(dialog.Footer);
        dialog.Section.Children.Add(viewport); dialog.Section.Children.Add(error); dialog.Section.Children.Add(footer);
        EventHandler<SizeChangedEventArgs> resized = (_, _) => viewport.MaxHeight = Math.Max(0, ClientSize.Height - 230);
        SizeChanged += resized;
        try { await OpenPageDialogAsync(dialog, dialog); }
        finally { SizeChanged -= resized; }
        RefreshContextUsage();
    }
}
