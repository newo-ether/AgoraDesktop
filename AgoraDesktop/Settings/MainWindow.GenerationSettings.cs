using System;
using System.Globalization;
using System.Linq;
using Agora.Storage;
using Avalonia.Controls;

namespace AgoraDesktop;

public partial class MainWindow
{
    private const string GenerationSettingsIcon = RoundedIcons.Tune;

    private bool ApplyGenerationDefault(string field, double? value, bool rerender)
    {
        try
        {
            _runtime.ConfigureGenerationDefault(field, value);
            if (rerender) RenderGenerationSettings();
            RefreshContextUsage();
            return true;
        }
        catch (Exception error) { Notice(error.Message); RenderGenerationSettings(); return false; }
    }

    private void RenderGenerationSettings()
    {
        if (_settingsPage is null || _settingsDestination != "generation") return;
        var values = _runtime.ReadGenerationDefaults();
        var body = _settingsPage.Body; body.Children.Clear();
        AddGenerationControls(body);
        AddImageQuality(body);
        string[] fields = ["temperature", "maxTokens", "topP", "frequencyPenalty", "presencePenalty"];
        string[] titles = ["Temperature", "Max Output Tokens", "Top P", "Frequency Penalty", "Presence Penalty"];
        string[] descriptions = ["Controls randomness (0.0 = deterministic, 2.0 = creative)", "Maximum tokens in response", "Nucleus sampling threshold (0.0-1.0)",
            "Penalize token repetition (-2.0 to 2.0)", "Encourage topic diversity (-2.0 to 2.0)"];
        double?[] current = [values.Temperature, values.MaxTokens, values.TopP, values.FrequencyPenalty, values.PresencePenalty];
        var rows = new Control[fields.Length];
        for (int index = 0; index < fields.Length; index++)
        {
            string field = fields[index];
            double? saved = current[index];
            int[]? presets = field == "maxTokens" ? GenerationParameters.OutputPresets : null;
            double minimum = index < 3 ? 0 : -2;
            double maximum = presets is not null ? presets.Length - 1 : field == "topP" ? 1 : 2;
            double midpoint = presets is not null ? 3 : (minimum + maximum) / 2;
            double position = saved is null ? midpoint : presets is null ? saved.Value
                : Enumerable.Range(0, presets.Length).MinBy(i => Math.Abs(presets[i] - saved.Value));
            double Actual(double value) => presets is null ? value : presets[(int)Math.Round(value)];
            bool Specified(double value) => saved is not null || Math.Abs(value - midpoint) > .0001;
            rows[index] = new DesktopSettingsSlider("SettingsGeneration_" + field, titles[index], descriptions[index], GenerationSettingsIcon,
                minimum, maximum, position, presets is not null, ReducedMotion,
                value => Actual(value).ToString(presets is null ? "F2" : "0", CultureInfo.InvariantCulture),
                value =>
                {
                    if (Specified(value) && ApplyGenerationDefault(field, Actual(value), false)) saved = Actual(value);
                }, Specified, () => ApplyGenerationDefault(field, null, true));
        }
        body.Children.Add(DesktopSettingsPage.Group("Default Generation Parameters", rows));
    }
}
