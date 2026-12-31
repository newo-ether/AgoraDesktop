using Avalonia;
using Avalonia.Media.Imaging;
using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class WindowChecks
{
    internal const string Model = "GPT 6.3 Astra";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    internal static int SettingsTestHeight(int width) => width switch { 480 => 720, 800 => 700, _ => 800 };

    internal static void Check(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    internal static void CheckModelRow(Button row, bool multiple = false)
    {
        Check((multiple ? row is MaterialCheckBox : row is MaterialRadioButton) &&
            row.Classes.Contains("interactionChoice") && !row.Classes.Contains("promptChoice") &&
            row.MinHeight == 64 && row.Padding == new Thickness(12, 12) &&
            row.Content is StackPanel labels && labels.Children.Count == 2 &&
            labels.Children[0] is TextBlock { FontSize: 16, LineHeight: 24, TextWrapping: TextWrapping.Wrap } &&
            labels.Children[1] is TextBlock { Name: "ModelProvider", FontSize: 11, LineHeight: 16 } &&
            !string.IsNullOrWhiteSpace(AutomationProperties.GetName(row)), row.Name + " uses the shared model row");
    }

    internal static void ClickMenuItem(MaterialMoreMenu menu, string name)
    {
        var button = menu.Items.FirstOrDefault(item => item.Name == name) ?? throw new InvalidOperationException($"Missing menu item {name}");
        if (!button.IsEffectivelyEnabled) throw new InvalidOperationException($"Disabled menu item {name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}

// Each scenario borrows the original window and fake transport for one test lifetime.
internal abstract class WindowFixture(MainWindow testWindow, FakeProvider testProvider)
{
    protected readonly MainWindow window = testWindow;
    protected readonly FakeProvider provider = testProvider;

    protected async Task Snapshot(string label)
    {
        if (Environment.GetEnvironmentVariable("AGORA_UI_SCREENSHOTS") is not { Length: > 0 } directory) return;
        await Task.Delay(450);
        Directory.CreateDirectory(directory);
        using var snapshot = new RenderTargetBitmap(PixelSize.FromSize(window.Bounds.Size, 1));
        snapshot.Render(window);
        snapshot.Save(Path.Combine(directory, $"{label}-{window.Width}.png"), PngBitmapEncoderOptions.Default);
    }

    protected T? Lookup<T>(string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

    protected T Find<T>(string name) where T : Control =>
        Lookup<T>(name) ?? throw new InvalidOperationException($"Missing {name}");

    protected void Click(string name)
    {
        var button = Find<Button>(name);
        if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible)
            throw new InvalidOperationException($"Unavailable button {name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    protected async Task UntilAsync(Func<bool> condition, string label)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > Limit) throw new TimeoutException($"{label} at {window.Width}px");
            await Task.Delay(12);
        }
        Console.WriteLine($"PASS {window.Width}px {label}");
    }

    protected async Task<MaterialMoreMenu> MenuAsync(string label)
    {
        MaterialMoreMenu? menu = null;
        await UntilAsync(() => (menu = window.GetVisualDescendants().OfType<MaterialMoreMenu>().FirstOrDefault()) is not null, label);
        return menu!;
    }

    protected async Task<FakeProvider.Response> SendAsync()
    {
        Find<TextBox>("DraftInput").Text = "Review this example.";
        await UntilAsync(() => Find<Button>("SendButton").IsEffectivelyEnabled, "send enabled");
        Click("SendButton");
        return await provider.NextAsync().WaitAsync(Limit);
    }

    protected StackPanel Details => Find<StackPanel>("DetailContent");
    protected async Task CloseDetailsAsync()
    {
        Click("CloseDetails");
        await UntilAsync(() => !Find<Control>("DetailLayer").IsVisible, "details closed");
    }

    protected async Task NewChatAsync()
    {
        var welcome = Find<Control>("Welcome");
        Click("NewChatButton");
        await UntilAsync(() => welcome.IsVisible && welcome.RenderTransform is ScaleTransform { ScaleX: > .6 and < 1 },
            "welcome scaling");
        await UntilAsync(() => welcome.Opacity == 1 && welcome.RenderTransform is ScaleTransform { ScaleX: 1 },
            "welcome settled");
        Check(Find<TextBlock>("ModelLabel").Text == Model, "built-in model label");
    }

    protected Task ContextLabelAsync(string budget) => UntilAsync(
        () => Lookup<Button>("ContextButton") is { } button &&
            AutomationProperties.GetName(button)?.Contains("/ " + budget, StringComparison.Ordinal) == true,
        "composer context updates to " + budget);
}
