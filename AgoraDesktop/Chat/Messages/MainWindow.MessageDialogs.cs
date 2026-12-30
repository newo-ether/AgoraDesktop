using System;
using System.Globalization;
using System.Threading.Tasks;
using Agora.Storage;
using Agora.Execution;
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
    private async void ShowMessageInfo(StoredMessage row)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Message Info"), ReducedMotion);
        var lines = new StackPanel { Name = "MessageInfoList", Spacing = 8 };
        void Line(string text)
        {
            var line = new SelectableTextBlock { Text = text, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            line.Bind(ForegroundProperty, this.GetResourceObservable("Muted")); lines.Children.Add(line);
        }
        Line(UiText.Format("Time: %1$s", DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        if (row.Role == StoredMessageRole.Model)
        {
            var usage = ProviderTokenUsage.FromPersisted(row.Payload.Element);
            static long? NonNegative(long value) => value >= 0 ? value : null;
            long? input = null, output = null, cached = usage?.CachedInputTokenCount;
            double? speed = null;
            if (usage != null)
            {
                long? derivedInput = cached.HasValue && usage.UncachedInputTokenCount is { } uncached
                    ? ProviderTokenUsage.AddCounts(cached.Value, uncached)
                    : usage.OutputTokenCount is { } reported ? NonNegative(usage.TotalTokenCount - reported) : null;
                input = usage.InputTokenCount ?? derivedInput;
                output = usage.OutputTokenCount ?? (input is { } count ? NonNegative(usage.TotalTokenCount - count) : null);
                if (usage.GenerationDurationMs is { } duration && duration > 0 && output is { } tokens && tokens > 0)
                    speed = tokens * 1000.0 / duration;
            }
            string inputText = input is not { } inputValue ? "\u2014"
                : cached is { } cachedValue ? UiText.Format("%1$d tokens (%2$d cached)", inputValue, cachedValue)
                : UiText.Format("%1$d tokens", inputValue);
            string outputText = output is { } outputValue ? UiText.Format("%1$d tokens", outputValue) : "\u2014";
            Line(UiText.Format("Model: %1$s", (string.IsNullOrEmpty(row.ModelName) ? UiText.Get("Unknown") : _runtime.ReadModelNames().Label(row.ModelName))));
            Line(UiText.Format("Input: %1$s", inputText));
            Line(UiText.Format("Output: %1$s", outputText));
            Line(UiText.Format("Average generation speed: %1$s", (speed is { } rate && double.IsFinite(rate)
                ? UiText.Format("~%1$s token/s", rate.ToString("F1", CultureInfo.CurrentCulture)) : "\u2014")));
        }
        dialog.Section.Children.Add(lines);
        var close = MaterialControls.DialogAction("Close", "CloseMessageInfo");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, close);
    }

    private async Task<string?> EditMessageTextAsync(StoredMessage row)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Edit"), ReducedMotion);
        var input = new MaterialTextField { Name = "MessageEditText", Text = StringValue(row.Payload.Element, "text"),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinLines = 6, MaxLines = 6, MinHeight = 120, MaxHeight = Math.Max(120, ClientSize.Height * .4),
            FontSize = 16, LineHeight = 25 };
        AutomationProperties.SetName(input, UiText.Get("Edit"));
        dialog.Section.Children.Add(input);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelMessageEdit");
        var save = MaterialControls.DialogAction("Save", "SaveMessageEdit");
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
