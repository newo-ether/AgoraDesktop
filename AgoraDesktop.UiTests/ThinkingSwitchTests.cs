using static AgoraDesktop.UiTests.ModelContextTests;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ThinkingSwitchTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    public static async Task CheckThinkingSwitchAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var dir = Directory.CreateTempSubdirectory("Agora-ThinkingSwitch-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var vault = new ProviderWaitTests.PausedVault();
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(dir.FullName), client, providerVault: vault);
            const string model = "gpt-6.3-astra";
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [model, Fetched.Model]);
            runtime.SetEnabledModels([new("OpenAI", model), Fetched]);
            runtime.Settings.Update(root =>
            {
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = model;
                root["thinkingEnabled"] = false;
                root["titleGenerationEnabled"] = false;
                root["themeMode"] = width == 480 ? "DARK" : "LIGHT";
                root["desktopAutoUpdateCheck"] = false;
            });
            using var hold = vault.Pause();
            var host = new MainWindow(runtime)
            {
                Width = width, MinWidth = width, Height = 760, ShowActivated = false, ShowInTaskbar = false
            };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new ThinkingSwitchTests(host, provider);
                await hold.Entered.WaitAsync(Limit);
                await test.UntilAsync(() => test.Lookup<Button>("ModelButton") is
                    { IsEffectivelyEnabled: true, Bounds.Height: > 0 }, "model picker available during credential lookup");
                Check(!test.Find<Button>("ToolsButton").IsEffectivelyEnabled,
                    "tools cannot capture an unresolved model");
                hold.Dispose();
                await test.UntilAsync(() => test.Lookup<Button>("ToolsButton") is
                    { IsEffectivelyEnabled: true, Bounds.Height: > 0 }, "composer ready");
                Check(test.Find<TextBlock>("ModelLabel").Text == Model, "tools are available with the loaded model");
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
                test.Find<Button>("DetailHandle").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await test.UntilAsync(() => !test.Find<Control>("DetailLayer").IsVisible, "effort sheet dismissed");
                await test.CheckToolsModelReloadAsync(runtime, vault);
                Check(provider.Requests == 0, "tools and model refreshes never send a generation");
                if (width == 1280) await test.CheckStopDuringToolsReloadAsync(runtime, vault);
            }
            finally
            {
                hold.Dispose();
                await host.CloseRuntimeAsync();
                host.Close();
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    private async Task CheckToolsModelReloadAsync(DesktopRuntime runtime, ProviderWaitTests.PausedVault vault)
    {
        var tools = Find<Button>("ToolsButton");
        var label = Find<TextBlock>("ModelLabel");
        using (var pending = vault.Pause())
        {
            Click("ModelButton");
            await pending.Entered.WaitAsync(Limit);
            Check(!tools.IsEffectivelyEnabled, "manual reload cannot publish a stale tools menu");
            window.StartNewChat();
            await UntilAsync(() => tools.IsEffectivelyEnabled && label.Text == Model,
                "a new chat can load its model before the old reload returns");
            Click("ToolsButton");
            var current = await MenuAsync("current tools menu");
            pending.Dispose();
            await UntilAsync(() => current.Surface.Opacity > .99, "new tools menu settled");
            Check(current.IsAttachedToVisualTree() && Find<Button>("Chat_thinkingEnabled").IsEffectivelyEnabled,
                "old picker cannot replace current tools");
            current.Close();
            await UntilAsync(() => !current.IsAttachedToVisualTree(), "tools dismissed");
        }
        vault.FailReads = true;
        window.StartNewChat();
        await UntilAsync(() => tools.IsEffectivelyEnabled && label.Text == UiText.Get("No model selected"),
            "credential failure releases the tools button");
        vault.FailReads = false;
        Click("ModelButton");
        var reloaded = await MenuAsync("recovered model menu");
        Check(label.Text == Model && tools.IsEnabled, "successful reload restores the selected model");
        var choices = runtime.ReadChatModels(null, webSelector: true).Choices.ToList();
        int next = choices.FindIndex(choice => choice.Reference == Fetched);
        ClickMenuItem(reloaded, "ChatModel" + next);
        await UntilAsync(() => !reloaded.IsAttachedToVisualTree() && tools.IsEffectivelyEnabled && label.Text == choices[next].Label,
            "draft selection reloads model and tools");
        await ContextLabelAsync("125K");
        runtime.SetEnabledModels([]);
        window.StartNewChat();
        await UntilAsync(() => tools.IsEffectivelyEnabled && label.Text == UiText.Get("No model selected"),
            "tools available without any configured model");
        Click("ToolsButton");
        var empty = await MenuAsync("tools without model");
        await UntilAsync(() => empty.Surface.Opacity > .99, "empty tools menu settled");
        Check(!Find<Button>("Chat_thinkingEnabled").IsEffectivelyEnabled &&
            Find<Button>("ComposerAdvancedMenu").IsEffectivelyEnabled, "only model-dependent settings are unavailable");
        empty.Close();
        await UntilAsync(() => !empty.IsAttachedToVisualTree(), "empty tools dismissed");
    }

    private async Task CheckStopDuringToolsReloadAsync(DesktopRuntime runtime, ProviderWaitTests.PausedVault vault)
    {
        // The streaming fixture accepts only its exact, synthetic model ID.
        DesktopModelReference model = new("OpenAI", Model);
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        window.StartNewChat();
        var tools = Find<Button>("ToolsButton");
        await UntilAsync(() => tools.IsEffectivelyEnabled && Find<TextBlock>("ModelLabel").Text == Model, "stream model loaded");
        await using var response = await SendAsync();
        var send = Find<Button>("SendButton");
        await UntilAsync(() => tools.IsEffectivelyEnabled && send.IsEffectivelyEnabled &&
            AutomationProperties.GetName(send) == UiText.Get("Stop"), "stream ready to stop");
        using var pending = vault.Pause();
        Click("ModelButton");
        await pending.Entered.WaitAsync(Limit);
        Check(!tools.IsEffectivelyEnabled && send.IsEffectivelyEnabled &&
            AutomationProperties.GetName(send) == UiText.Get("Stop"), "model reload leaves stop available");
        Click("SendButton");
        await UntilAsync(() => runtime.Store.ReadGeneratingConversations().Count == 0, "stop completes while the vault is waiting");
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
            var bytes = CrossfadeTests.Sample(mark, 1.25);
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
