using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    public static async Task CheckThinkingSwitchAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var dir = Directory.CreateTempSubdirectory("Agora-ThinkingSwitch-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(dir.FullName), client);
            const string model = "gpt-6.3-astra";
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [model]);
            runtime.SetEnabledModels([new("OpenAI", model)]);
            runtime.Settings.Update(root =>
            {
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = model;
                root["thinkingEnabled"] = false;
                root["themeMode"] = width == 480 ? "DARK" : "LIGHT";
                root["desktopAutoUpdateCheck"] = false;
            });
            var host = new MainWindow(runtime) { Width = width, MinWidth = width, Height = 760 };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new WindowTests(host, provider);
                await test.UntilAsync(() => test.Lookup<Button>("ToolsButton") is
                    { IsEffectivelyEnabled: true, Bounds.Height: > 0 }, "composer ready");
                test.Click("ToolsButton");
                var menu = await test.MenuAsync("tools menu");
                await test.UntilAsync(() => menu.Surface.Opacity > .99, "tools menu settled");
                var row = test.Find<Button>("Chat_thinkingEnabled");
                Check(row.IsEffectivelyEnabled, "locked Thinking still offers effort settings");
                CheckThinkingColors(row);
                ClickMenuItem(menu, row.Name!);
                await test.UntilAsync(() => test.Lookup<StackPanel>("DetailContent")?.GetVisualDescendants()
                    .OfType<MaterialSwitch>().Any(s => s.Bounds.Height > 0) == true, "effort sheet opened");
                CheckThinkingColors(test.Details);
                Check(test.Find<Control>("Panel_thinkingLevel").IsEffectivelyEnabled, "effort slider remains editable");
            }
            finally { host.Close(); }
        }
        finally { dir.Delete(recursive: true); }
    }

    private static void CheckThinkingColors(Control container)
    {
        var toggle = container.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "thinkingEnabled");
        var mark = (MaterialSwitch)toggle.Content!;
        Check(mark.IsChecked && !mark.IsEffectivelyEnabled && toggle.Opacity == 1, "locked on without double dimming");
        Color Resource(string key) => mark.TryFindResource(key, mark.ActualThemeVariant, out var value)
            ? ((ISolidColorBrush)value!).Color : throw new InvalidOperationException(key);
        Color Pixel(double x)
        {
            var size = PixelSize.FromSize(mark.Bounds.Size, 1.25);
            var bytes = Sample(mark, 1.25);
            int offset = (size.Height / 2 * size.Width + (int)(size.Width * x)) * 4;
            return Color.FromArgb(bytes[offset + 3], bytes[offset + 2], bytes[offset + 1], bytes[offset]);
        }
        var surface = Resource("Surface");
        var fill = Resource("DisabledFill");
        var track = Pixel(.25);
        bool Near(byte actual, byte bg, byte fg) => Math.Abs(actual - (bg + (fg - bg) * fill.A / 255d)) <= 2;
        Check(track.A == 255 && Near(track.R, surface.R, fill.R) && Near(track.G, surface.G, fill.G)
            && Near(track.B, surface.B, fill.B) && Pixel(.70) == surface, "disabled track and thumb use neutral surface colors");
        toggle.IsEnabled = true;
        Check(Pixel(.25) == Resource("Primary"), "editable on switch keeps primary color");
        toggle.IsEnabled = false;
        Check(Pixel(.25) == track, "disabling without changing checked state restores neutral track");
    }
}
