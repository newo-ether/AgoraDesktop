using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using System.Linq;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private WebPageDialog? _pageDialog;

    private async Task<string?> OpenPageDialogAsync(WebPageDialog dialog, Control? initialFocus = null)
    {
        if (_pageDialog is not null) return null;
        var restore = FocusManager?.GetFocusedElement();
        _pageDialog = dialog;
        UpdateOverlayInput();
        dialog.ZIndex = 20;
        Grid.SetRow(dialog, 1);
        Shell.Children.Add(dialog);
        foreach (var scroll in dialog.GetVisualDescendants().OfType<ScrollViewer>())
            if (scroll.TemplatedParent is null) SmoothScroll.Attach(scroll, () => ReducedMotion);
        dialog.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_pageDialog, dialog)) (initialFocus ?? dialog.Footer.Children[0]).Focus();
        }, DispatcherPriority.Loaded);
        try { return await dialog.Completion; }
        finally
        {
            Shell.Children.Remove(dialog);
            _pageDialog = null;
            UpdateOverlayInput();
            restore?.Focus();
            Dispatcher.UIThread.Post(TryOpenMediaEditor, DispatcherPriority.Background);
        }
    }

    internal static Button PageDialogAction(string text, string? name = null)
    {
        text = UiText.Get(text);
        var button = new Button { Name = name, Classes = { "preview", "textAction", "pageDialogAction" },
            Content = new TextBlock { Text = text, FontSize = 13, LineHeight = 18,
                FontWeight = FontWeight.Medium, LetterSpacing = .1 } };
        AutomationProperties.SetName(button, text);
        return button;
    }

    private async void ShowMessageInfo(StoredMessage row)
    {
        var dialog = new WebPageDialog("Message Info", ReducedMotion);
        var lines = new StackPanel { Name = "MessageInfoList", Spacing = 8 };
        void Line(string text)
        {
            var line = new SelectableTextBlock { Text = text, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            line.Bind(ForegroundProperty, this.GetResourceObservable("Muted")); lines.Children.Add(line);
        }
        Line("Time: " + DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        if (row.Role != StoredMessageRole.User)
        {
            var payload = row.Payload.Element;
            string Count(string key) => payload.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out long count) && count >= 0 ? count.ToString(CultureInfo.InvariantCulture) : "\u2014";
            string input = Count("inputTokenCount"), cached = Count("cachedInputTokenCount"), output = Count("outputTokenCount");
            Line("Model: " + (string.IsNullOrEmpty(row.ModelName) ? "Unknown" : _runtime.ReadModelNames().Label(row.ModelName)));
            Line("Input: " + (input == "\u2014" ? input : input + " tokens" + (cached == "\u2014" ? "" : " (" + cached + " cached)")));
            Line("Output: " + (output == "\u2014" ? output : output + " tokens"));
            if (payload.TryGetProperty("tokensPerSecond", out var speed) && speed.ValueKind == JsonValueKind.Number &&
                speed.TryGetDouble(out var rate) && double.IsFinite(rate) && rate >= 0)
                Line("Average generation speed: ~" + rate.ToString("F1", CultureInfo.InvariantCulture) + " token/s");
        }
        dialog.Section.Children.Add(lines);
        var close = PageDialogAction("Close", "CloseMessageInfo");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, close);
    }

    private async Task<string?> EditMessageTextAsync(StoredMessage row)
    {
        var dialog = new WebPageDialog("Edit", ReducedMotion);
        var input = new TextBox { Name = "MessageEditText", Text = StringValue(row.Payload.Element, "text"),
            Classes = { "materialField" }, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinLines = 6, MaxLines = 6, MinHeight = 120, MaxHeight = Math.Max(120, ClientSize.Height * .4),
            FontSize = 16, LineHeight = 25 };
        AutomationProperties.SetName(input, "Edit");
        dialog.Section.Children.Add(input);
        var cancel = PageDialogAction("Cancel", "CancelMessageEdit");
        var save = PageDialogAction("Save", "SaveMessageEdit");
        void Validate() => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        void Save() { if (save.IsEnabled) dialog.Dismiss(input.Text); }
        input.TextChanging += (_, _) => Validate(); Validate();
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            { Save(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        cancel.Click += (_, _) => dialog.Dismiss(); save.Click += (_, _) => Save();
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, input);
    }
}
