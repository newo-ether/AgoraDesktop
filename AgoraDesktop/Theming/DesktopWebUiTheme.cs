using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia.Media;

namespace AgoraDesktop;

/// <summary>
/// Mirrors Android's WebUiTheme.toCss: the browser reads every Material role and the app font
/// from /theme.css, so the web UI follows the app's palette, mode and font instead of its own
/// stylesheet fallback.
/// </summary>
internal static class DesktopWebUiTheme
{
    private const string SystemStack = "system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif";

    // DesktopPalette.RoleNames indices used below.
    private const int OnSurface = 1, Muted = 2, Primary = 3, Secondary = 4, Tertiary = 5, OnPrimary = 6, SurfaceVariant = 7,
        Selection = 8, OnSelection = 9, PrimaryContainer = 10, OnPrimaryContainer = 11, SurfaceContainer = 12,
        SurfaceHigh = 13, SurfaceHighest = 14, Outline = 15, OutlineVariant = 16, Error = 17, SurfaceContainerLow = 18;

    /// <param name="roles">The resolved palette, in <see cref="DesktopPalette.RoleNames"/> order.</param>
    /// <param name="surface">The background after the AMOLED override.</param>
    /// <param name="dark">True for the dark scheme.</param>
    public static string BuildCss(Color[] roles, Color surface, bool dark)
    {
        var map = new SortedDictionary<string, Color>(StringComparer.Ordinal)
        {
            ["background"] = surface,
            ["error"] = roles[Error],
            // Every generated preset keeps Material's error ramp: BA1A1A light, FFB4AB dark.
            ["error-container"] = Color.Parse(dark ? "#93000a" : "#ffdad6"),
            ["on-background"] = roles[OnSurface],
            ["on-error"] = Color.Parse(dark ? "#690005" : "#ffffff"),
            ["on-error-container"] = Color.Parse(dark ? "#ffdad6" : "#93000a"),
            ["on-primary"] = roles[OnPrimary],
            ["on-primary-container"] = roles[OnPrimaryContainer],
            ["on-secondary-container"] = roles[OnSelection],
            ["on-surface"] = roles[OnSurface],
            ["on-surface-variant"] = roles[Muted],
            ["outline"] = roles[Outline],
            ["outline-variant"] = roles[OutlineVariant],
            ["primary"] = roles[Primary],
            ["primary-container"] = roles[PrimaryContainer],
            ["secondary"] = roles[Secondary],
            ["secondary-container"] = roles[Selection],
            ["surface"] = surface,
            ["surface-container"] = roles[SurfaceContainer],
            ["surface-container-high"] = roles[SurfaceHigh],
            ["surface-container-highest"] = roles[SurfaceHighest],
            ["surface-container-low"] = roles[SurfaceContainerLow],
            ["surface-container-lowest"] = surface,
            ["surface-variant"] = roles[SurfaceVariant],
            ["tertiary"] = roles[Tertiary],
        };
        var css = new StringBuilder();
        // The bundled Mi Outfit variable font covers the whole weight range, so one face is enough.
        css.Append("@font-face{font-family:\"AgoraApp\";src:url(\"/fonts/app\") format(\"truetype\");font-weight:100 900;font-display:swap}\n");
        css.Append(":root{color-scheme:").Append(dark ? "dark" : "light").Append(';');
        foreach (var (role, color) in map) css.Append("--md-").Append(role).Append(':').Append(Hex(color)).Append(';');
        css.Append("--mono-font:\"AgoraMono\",\"AgoraApp\",ui-monospace,monospace;");
        css.Append("--app-font:\"AgoraApp\",").Append(SystemStack).Append("}\n");
        return css.ToString();
    }

    private static string Hex(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:x2}{color.G:x2}{color.B:x2}");
}
