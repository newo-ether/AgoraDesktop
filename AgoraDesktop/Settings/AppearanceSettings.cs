using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class AppearanceSettings(IAppearanceSettings settings, ISettingsSurface surface,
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

    // Material icon paths for the corresponding Android Appearance rows, viewport 24.
    private const string LightModeIcon = "M12 7 c-2.76 0 -5 2.24 -5 5 s2.24 5 5 5 s5 -2.24 5 -5 S14.76 7 12 7 L12 7 Z M2 13 l2 0 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 l-2 0 c-0.55 0 -1 0.45 -1 1 S1.45 13 2 13 Z M20 13 l2 0 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 l-2 0 c-0.55 0 -1 0.45 -1 1 S19.45 13 20 13 Z M11 2 v2 c0 0.55 0.45 1 1 1 s1 -0.45 1 -1 V2 c0 -0.55 -0.45 -1 -1 -1 S11 1.45 11 2 Z M11 20 v2 c0 0.55 0.45 1 1 1 s1 -0.45 1 -1 v-2 c0 -0.55 -0.45 -1 -1 -1 C11.45 19 11 19.45 11 20 Z M5.99 4.58 c-0.39 -0.39 -1.03 -0.39 -1.41 0 c-0.39 0.39 -0.39 1.03 0 1.41 l1.06 1.06 c0.39 0.39 1.03 0.39 1.41 0 s0.39 -1.03 0 -1.41 L5.99 4.58 Z M18.36 16.95 c-0.39 -0.39 -1.03 -0.39 -1.41 0 c-0.39 0.39 -0.39 1.03 0 1.41 l1.06 1.06 c0.39 0.39 1.03 0.39 1.41 0 c0.39 -0.39 0.39 -1.03 0 -1.41 L18.36 16.95 Z M19.42 5.99 c0.39 -0.39 0.39 -1.03 0 -1.41 c-0.39 -0.39 -1.03 -0.39 -1.41 0 l-1.06 1.06 c-0.39 0.39 -0.39 1.03 0 1.41 s1.03 0.39 1.41 0 L19.42 5.99 Z M7.05 18.36 c0.39 -0.39 0.39 -1.03 0 -1.41 c-0.39 -0.39 -1.03 -0.39 -1.41 0 l-1.06 1.06 c-0.39 0.39 -0.39 1.03 0 1.41 s1.03 0.39 1.41 0 L7.05 18.36 Z";
    private const string DarkModeIcon = "M11.01 3.05 C6.51 3.54 3 7.36 3 12 c0 4.97 4.03 9 9 9 c4.63 0 8.45 -3.5 8.95 -8 c0.09 -0.79 -0.78 -1.42 -1.54 -0.95 c-0.84 0.54 -1.84 0.85 -2.91 0.85 c-2.98 0 -5.4 -2.42 -5.4 -5.4 c0 -1.06 0.31 -2.06 0.84 -2.89 C12.39 3.94 11.9 2.98 11.01 3.05 Z";
    private const string DeviceThemeIcon = "M20 4 H4 C2.9 4 2 4.9 2 6 v12 c0 1.1 0.9 2 2 2 h16 c1.1 0 2 -0.9 2 -2 V6 C22 4.9 21.1 4 20 4 Z M17.15 12.35 L16 13.5 v2 c0 0.28 -0.22 0.5 -0.5 0.5 h-2 l-1.15 1.15 c-0.2 0.2 -0.51 0.2 -0.71 0 L10.5 16 h-2 C8.22 16 8 15.78 8 15.5 v-2 l-1.15 -1.15 c-0.2 -0.2 -0.2 -0.51 0 -0.71 L8 10.5 v-2 C8 8.22 8.22 8 8.5 8 h2 l1.15 -1.15 c0.2 -0.2 0.51 -0.2 0.71 0 L13.5 8 h2 C15.78 8 16 8.22 16 8.5 v2 l1.15 1.15 C17.34 11.84 17.34 12.16 17.15 12.35 Z M12 9 v6 c1.66 0 3 -1.34 3 -3 C15 10.34 13.66 9 12 9 Z";
    private const string ContrastIcon = "M12 22 c5.52 0 10 -4.48 10 -10 S17.52 2 12 2 S2 6.48 2 12 S6.48 22 12 22 Z M13 4.07 c3.94 0.49 7 3.85 7 7.93 s-3.05 7.44 -7 7.93 V4.07 Z";
    private const string SchemeStyleIcon = "M2.53 19.65 l1.34 0.56 v-9.03 l-2.43 5.86 c-0.41 1.02 0.08 2.19 1.09 2.61 Z M22.03 15.95 L17.07 3.98 c-0.31 -0.75 -1.04 -1.21 -1.81 -1.23 c-0.26 0 -0.53 0.04 -0.79 0.15 L7.1 5.95 c-0.75 0.31 -1.21 1.03 -1.23 1.8 c-0.01 0.27 0.04 0.54 0.15 0.8 l4.96 11.97 c0.31 0.76 1.05 1.22 1.83 1.23 c0.26 0 0.52 -0.05 0.77 -0.15 l7.36 -3.05 c1.02 -0.42 1.51 -1.59 1.09 -2.6 Z M7.88 8.75 c-0.55 0 -1 -0.45 -1 -1 s0.45 -1 1 -1 s1 0.45 1 1 s-0.45 1 -1 1 Z M5.88 19.75 c0 1.1 0.9 2 2 2 h1.45 l-3.45 -8.34 v6.34 Z";
    private const string BlurModeIcon = "M6 13 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M6 17 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M6 9 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M3 9.5 c-0.28 0 -0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 s0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 Z M6 5 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M21 10.5 c0.28 0 0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 s-0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 Z M14 7 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 s-1 0.45 -1 1 s0.45 1 1 1 Z M14 3.5 c0.28 0 0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 s-0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 Z M3 13.5 c-0.28 0 -0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 s0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 Z M10 20.5 c-0.28 0 -0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 s0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 Z M10 3.5 c0.28 0 0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 s-0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 Z M10 7 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 s-1 0.45 -1 1 s0.45 1 1 1 Z M10 12.5 c-0.83 0 -1.5 0.67 -1.5 1.5 s0.67 1.5 1.5 1.5 s1.5 -0.67 1.5 -1.5 s-0.67 -1.5 -1.5 -1.5 Z M18 13 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M18 17 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M18 9 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M18 5 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M21 13.5 c-0.28 0 -0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 s0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 Z M14 17 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M14 20.5 c-0.28 0 -0.5 0.22 -0.5 0.5 s0.22 0.5 0.5 0.5 s0.5 -0.22 0.5 -0.5 s-0.22 -0.5 -0.5 -0.5 Z M10 8.5 c-0.83 0 -1.5 0.67 -1.5 1.5 s0.67 1.5 1.5 1.5 s1.5 -0.67 1.5 -1.5 s-0.67 -1.5 -1.5 -1.5 Z M10 17 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 s1 -0.45 1 -1 s-0.45 -1 -1 -1 Z M14 12.5 c-0.83 0 -1.5 0.67 -1.5 1.5 s0.67 1.5 1.5 1.5 s1.5 -0.67 1.5 -1.5 s-0.67 -1.5 -1.5 -1.5 Z M14 8.5 c-0.83 0 -1.5 0.67 -1.5 1.5 s0.67 1.5 1.5 1.5 s1.5 -0.67 1.5 -1.5 s-0.67 -1.5 -1.5 -1.5 Z";
    private const string ReducedModeIcon = "M12 6 c-0.92 0 -1.8 0.22 -2.58 0.59 l7.99 7.99 C17.78 13.8 18 12.92 18 12 C18 8.69 15.31 6 12 6 Z M2.1 3.51 L2.1 3.51 c-0.39 0.39 -0.39 1.03 0 1.42 l1.56 1.56 c-1.25 1.88 -1.88 4.21 -1.59 6.7 c0.52 4.54 4.21 8.23 8.75 8.75 c2.49 0.28 4.81 -0.34 6.69 -1.59 l1.56 1.56 c0.39 0.39 1.03 0.39 1.42 0 l0 0 c0.39 -0.39 0.39 -1.02 0 -1.41 L3.51 3.51 C3.13 3.13 2.49 3.12 2.1 3.51 Z M12 20 c-4.41 0 -8 -3.59 -8 -8 c0 -1.48 0.41 -2.86 1.12 -4.06 l1.47 1.47 C6.22 10.2 6 11.08 6 12 c0 3.31 2.69 6 6 6 c0.92 0 1.8 -0.22 2.58 -0.59 l1.47 1.47 C14.86 19.59 13.48 20 12 20 Z M12 4 c4.41 0 8 3.59 8 8 c0 1.48 -0.41 2.86 -1.12 4.05 l1.45 1.45 C21.39 15.93 22 14.04 22 12 c0 -5.52 -4.48 -10 -10 -10 C9.96 2 8.07 2.61 6.49 3.66 l1.45 1.45 C9.14 4.41 10.52 4 12 4 Z";
    private const string BottomModeIcon = "M14.79 13 H13 V4 c0 -0.55 -0.45 -1 -1 -1 s-1 0.45 -1 1 v9 H9.21 c-0.45 0 -0.67 0.54 -0.35 0.85 l2.79 2.79 c0.2 0.2 0.51 0.2 0.71 0 l2.79 -2.79 c0.31 -0.31 0.09 -0.85 -0.36 -0.85 Z M4 20 c0 0.55 0.45 1 1 1 h14 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 H5 c-0.55 0 -1 0.45 -1 1 Z";
    private const string WrapModeIcon = "M5 7 h14 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 L5 5 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 Z M16.83 11 L5 11 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 h12.13 c1 0 1.93 0.67 2.09 1.66 c0.21 1.25 -0.76 2.34 -1.97 2.34 L15 17 v-0.79 c0 -0.45 -0.54 -0.67 -0.85 -0.35 l-1.79 1.79 c-0.2 0.2 -0.2 0.51 0 0.71 l1.79 1.79 c0.32 0.32 0.85 0.09 0.85 -0.35 L15 19 h2 c2.34 0 4.21 -2.01 3.98 -4.39 c-0.2 -2.08 -2.06 -3.61 -4.15 -3.61 Z M9 17 L5 17 c-0.55 0 -1 0.45 -1 1 s0.45 1 1 1 h4 c0.55 0 1 -0.45 1 -1 s-0.45 -1 -1 -1 Z";
    private const string ToolDisplayIcon = "F1 M10,20Q9.175,20 8.5875,19.4125Q8,18.825 8,18Q8,17.175 8.5875,16.5875Q9.175,16 10,16L20,16Q20.825,16 21.4125,16.5875Q22,17.175 22,18Q22,18.825 21.4125,19.4125Q20.825,20 20,20L10,20ZM10,14Q9.175,14 8.5875,13.4125Q8,12.825 8,12Q8,11.175 8.5875,10.5875Q9.175,10 10,10L20,10Q20.825,10 21.4125,10.5875Q22,11.175 22,12Q22,12.825 21.4125,13.4125Q20.825,14 20,14L10,14ZM10,8Q9.175,8 8.5875,7.4125Q8,6.825 8,6Q8,5.175 8.5875,4.5875Q9.175,4 10,4L20,4Q20.825,4 21.4125,4.5875Q22,5.175 22,6Q22,6.825 21.4125,7.4125Q20.825,8 20,8L10,8ZM4,8Q3.175,8 2.5875,7.4125Q2,6.825 2,6Q2,5.175 2.5875,4.5875Q3.175,4 4,4Q4.825,4 5.4125,4.5875Q6,5.175 6,6Q6,6.825 5.4125,7.4125Q4.825,8 4,8ZM4,14Q3.175,14 2.5875,13.4125Q2,12.825 2,12Q2,11.175 2.5875,10.5875Q3.175,10 4,10Q4.825,10 5.4125,10.5875Q6,11.175 6,12Q6,12.825 5.4125,13.4125Q4.825,14 4,14ZM4,20Q3.175,20 2.5875,19.4125Q2,18.825 2,18Q2,17.175 2.5875,16.5875Q3.175,16 4,16Q4.825,16 5.4125,16.5875Q6,17.175 6,18Q6,18.825 5.4125,19.4125Q4.825,20 4,20Z";
    private const string ThinkingDisplayIcon = "M19 13 H5 c-1.1 0 -2 0.9 -2 2 v4 c0 1.1 0.9 2 2 2 h14 c1.1 0 2 -0.9 2 -2 v-4 C21 13.9 20.1 13 19 13 Z M19 3 H5 C3.9 3 3 3.9 3 5 v4 c0 1.1 0.9 2 2 2 h14 c1.1 0 2 -0.9 2 -2 V5 C21 3.9 20.1 3 19 3 Z";
    private const string FunctionsIcon = "M16.5 4 H7.56 C6.7 4 6 4.7 6 5.56 c0 0.28 0.12 0.55 0.32 0.74 L12.5 12 l-6.18 5.7 c-0.2 0.19 -0.32 0.46 -0.32 0.74 C6 19.3 6.7 20 7.56 20 h8.94 c0.83 0 1.5 -0.67 1.5 -1.5 s-0.67 -1.5 -1.5 -1.5 H11 l3.59 -3.59 c0.78 -0.78 0.78 -2.05 0 -2.83 L11 7 h5.5 c0.83 0 1.5 -0.67 1.5 -1.5 S17.33 4 16.5 4 Z";
    private const string ExpandContentIcon = "F1 M7,17L10,17Q10.425,17 10.7125,17.2875Q11,17.575 11,18Q11,18.425 10.7125,18.7125Q10.425,19 10,19L6,19Q5.575,19 5.2875,18.7125Q5,18.425 5,18L5,14Q5,13.575 5.2875,13.2875Q5.575,13 6,13Q6.425,13 6.7125,13.2875Q7,13.575 7,14L7,17ZM17,7L14,7Q13.575,7 13.2875,6.7125Q13,6.425 13,6Q13,5.575 13.2875,5.2875Q13.575,5 14,5L18,5Q18.425,5 18.7125,5.2875Q19,5.575 19,6L19,10Q19,10.425 18.7125,10.7125Q18.425,11 18,11Q17.575,11 17.2875,10.7125Q17,10.425 17,10L17,7Z";
}
