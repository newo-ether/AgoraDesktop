using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed partial class AppearanceSettings(IAppearanceSettings settings, ISettingsSurface surface,
    DesktopSettingsPage page, Action apply)
{
    private const string AppearanceIcon = RoundedIcons.Palette;
    private int revision;

    public void Render()
    {
        if (!surface.IsCurrent(page)) return;
        int currentRender = ++revision;
        string? focused = (TopLevel.GetTopLevel(page)?.FocusManager?.GetFocusedElement() as Control)?.Name;
        var body = page.Body;
        body.Children.Clear();
        var options = settings.ReadAppearanceOptions();
        void ApplyAppearanceChange(Func<DesktopAppearanceOptions, DesktopAppearanceOptions> change, bool render = true)
        {
            if (revision != currentRender || !page.IsLoaded || !surface.IsCurrent(page)) return;
            try
            {
                var next = change(options);
                if (!settings.TryConfigure(options, next))
                {
                    surface.Notice(UiText.Get("Failed to submit. Please try again."));
                    render = true;
                }
                else options = next;
                apply();
            }
            catch (Exception error) { surface.Notice(error.Message); render = true; }
            if (render) Render();
        }
        Button Switch(string name, string title, string summary, string icon, Func<DesktopAppearanceOptions, bool> read,
            Func<DesktopAppearanceOptions, DesktopAppearanceOptions> change)
        {
            return DesktopSettingsPage.Switch(name, title, summary, icon, () => read(options),
                () => ApplyAppearanceChange(change, render: false), independentSwitch: name != "SettingsAmoled");
        }
        Button Choice(string name, string title, string summary, string current, string[] values, string[] labels,
            Func<DesktopAppearanceOptions, string, DesktopAppearanceOptions> change, string? icon = null)
        {
            var label = new TextBlock { Text = UiText.Get(labels[Array.IndexOf(values, current)]), FontSize = 14, LineHeight = 20,
                Width = name switch { "SettingsToolDisplay" => 72, "SettingsThinkingDisplay" => double.NaN, _ => 96 },
                Padding = new Thickness(0, 0, name == "SettingsThinkingDisplay" ? 0 : 4, 0),
                TextAlignment = TextAlignment.Right, MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            label.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Primary")); Button row = null!;
            row = DesktopSettingsPage.Row(name, UiText.Get(title), UiText.Get(summary), icon ?? AppearanceIcon, () => surface.ShowMenu(row,
                values.Select((value, index) => new MaterialMenuItem(name + "_" + value, UiText.Get(labels[index]), "",
                    () => ApplyAppearanceChange(currentOptions => change(currentOptions, value)), Trailing: name == "SettingsThemeMode"
                        ? SettingsControls.Glyph(value switch { "LIGHT" => LightModeIcon, "DARK" => DarkModeIcon, _ => DeviceThemeIcon })
                        : name == "SettingsColorScheme"
                        ? new Border { Name = "PaletteOptionSwatch", Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
                            Background = new SolidColorBrush(DesktopPalette.Read(value, options.SchemeStyle, page.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark)[3]),
                            VerticalAlignment = VerticalAlignment.Center } : null, Selected: value == current)).ToArray()), label);
            if (name == "SettingsColorScheme")
            {
                var grid = (Grid)row.Content!; grid.Children.RemoveAt(0);
                var swatch = new Border { Name = "SettingsPaletteSwatch", Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                swatch.Bind(Border.BackgroundProperty, page.GetResourceObservable("Primary")); grid.Children.Insert(0, swatch);
            }
            return row;
        }
        string themeIcon = options.ThemeMode == "LIGHT" ? LightModeIcon : options.ThemeMode == "DARK" ? DarkModeIcon : DeviceThemeIcon;
        string presetLabel = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(options.ColorScheme.ToLowerInvariant());
        string[] themeValues = ["LIGHT", "DARK", "FOLLOW_DEVICE"];
        string[] themeLabels = ["Light", "Dark", "Follow Device"];
        string[] styleLabels = ["Tonal Spot", "Expressive", "Vibrant", "Neutral"];
        string toolSummary = options.ToolDisplay switch
        {
            "timeline" => "Show answer, thinking, and tool blocks in chronological order",
            _ => "Keep timeline order but merge consecutive thinking, tool, and image blocks"
        };
        body.Children.Add(DesktopSettingsPage.Group("Theme & Color",
            Choice("SettingsThemeMode", "Theme Mode", themeLabels[Array.IndexOf(themeValues, options.ThemeMode)], options.ThemeMode, themeValues, themeLabels, (current, value) => current with { ThemeMode = value }, themeIcon),
            Switch("SettingsAmoled", "AMOLED", "Use pure white backgrounds in light themes and pure black in dark themes", ContrastIcon, value => value.Amoled, current => current with { Amoled = !current.Amoled }),
            Choice("SettingsColorScheme", "Color Scheme", presetLabel, options.ColorScheme, DesktopAppearanceOptions.AppearancePresets.ToArray(), DesktopAppearanceOptions.AppearancePresets.Select(value => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant())).ToArray(), (current, value) => current with { ColorScheme = value }),
            Choice("SettingsSchemeStyle", "Scheme Style", styleLabels[Array.IndexOf(DesktopAppearanceOptions.AppearanceStyles.ToArray(), options.SchemeStyle)], options.SchemeStyle, DesktopAppearanceOptions.AppearanceStyles.ToArray(), styleLabels, (current, value) => current with { SchemeStyle = value }, SchemeStyleIcon)));
        body.Children.Add(DesktopSettingsPage.Group("Motion & Feedback",
            Switch("SettingsReduceMotion", "Reduce Motion", "Reduce continuous and large spatial motion while keeping fades, direct gestures, and useful state feedback.", ReducedModeIcon, value => value.ReduceMotion, current => current with { ReduceMotion = !current.ReduceMotion })));
        var rows = new System.Collections.Generic.List<Control>
        {
            Switch("SettingsStickBottom", "Stick to Bottom", "Automatically follow new content while a response is generating.", BottomModeIcon, value => value.StickToBottom, current => current with { StickToBottom = !current.StickToBottom }),
            Switch("SettingsBlur", "Blur Effects", "Blur the top of the chat list under the toolbar. Turn off to save performance.", BlurModeIcon, value => value.Blur, current => current with { Blur = !current.Blur }),
            Switch("SettingsInlineDollarMath", "Parse $…$ as Inline Math", "When disabled, single-dollar expressions such as $ x $ remain ordinary text. Other math delimiters are unchanged.", FunctionsIcon, value => value.ParseInlineDollarMath, current => current with { ParseInlineDollarMath = !current.ParseInlineDollarMath }),
            Switch("SettingsCodeWrap", "Auto Wrap Code Blocks", "Wrap long lines inside code blocks instead of scrolling them horizontally.", WrapModeIcon, value => value.AutoWrapCodeBlocks, current => current with { AutoWrapCodeBlocks = !current.AutoWrapCodeBlocks }),
            new DesktopSettingsSlider("SettingsCodeFontSize", "Code Font Size", "Adjust text size inside standalone code blocks in chat.",
                RoundedIcons.Code, 10, 20, options.CodeBlockFontSizeSp, true, surface.ReducedMotion, value => $"{value:0} sp",
                value => ApplyAppearanceChange(current => current with { CodeBlockFontSizeSp = (int)Math.Round(value) }, render: false)),
            Choice("SettingsToolDisplay", "Thinking & Tool Blocks", toolSummary, options.ToolDisplay, ["timeline", "grouped_timeline"], ["Timeline", "Grouped"], (current, value) => current with { ToolDisplay = value }, ToolDisplayIcon)
        };
        if (options.ToolDisplay != "timeline") rows.Add(Choice("SettingsThinkingDisplay", "Thinking Segments", "Choose where thinking segments open", options.ThinkingDisplay,
            ["card", "bottom_sheet"], ["Card", "Bottom Sheet"], (current, value) => current with { ThinkingDisplay = value }, ThinkingDisplayIcon));
        if (options.ToolDisplay == "grouped_timeline" && options.ThinkingDisplay == "card") rows.Add(Switch("SettingsAutoExpand", "Auto-Expand Active Group",
            "Automatically expand the current thinking and tool group, then collapse it when the model moves on.", ExpandContentIcon, value => value.AutoExpand, current => current with { AutoExpand = !current.AutoExpand }));
        body.Children.Add(DesktopSettingsPage.Group("Chat Display", rows.ToArray()));
        if (focused is not null) page.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focused)?.Focus();
    }
}
