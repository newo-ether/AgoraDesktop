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
    private async void ShowMessageInfo(StoredMessage row)
    {
        var dialog = new WebPageDialog(UiText.Get("Message Info"), ReducedMotion);
        var lines = new StackPanel { Name = "MessageInfoList", Spacing = 8 };
        void Line(string text)
        {
            var line = new SelectableTextBlock { Text = text, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            line.Bind(ForegroundProperty, this.GetResourceObservable("Muted")); lines.Children.Add(line);
        }
        Line(UiText.Format("Time: %1$s", DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        if (row.Role == StoredMessageRole.Model)
        {
            var payload = row.Payload.Element;
            long? Count(string key) => payload.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out long count) && count >= 0 ? count : null;
            static long? NonNegative(long value) => value >= 0 ? value : null;
            static long AddCounts(long first, long second) => first >= long.MaxValue - second ? long.MaxValue : first + second;
            long? reportedInput = Count("inputTokenCount"), cached = Count("cachedInputTokenCount"),
                cacheWrite = Count("cacheWriteInputTokenCount"), uncached = Count("uncachedInputTokenCount"),
                reportedOutput = Count("outputTokenCount"), reasoning = Count("reasoningTokenCount"), total = Count("tokenCount");
            // Same presence rule as TokenUsage.fromPersisted: an all-zero or empty usage is absent.
            bool hasUsage = (total ?? 0) > 0 || reportedInput.HasValue || cached.HasValue || cacheWrite.HasValue ||
                uncached.HasValue || reportedOutput.HasValue || reasoning.HasValue;
            long? input = null, output = null;
            double? speed = null;
            if (hasUsage)
            {
                long totalTokens = total ?? 0;
                long? derivedInput = cached.HasValue && uncached.HasValue
                    ? AddCounts(cached.Value, uncached.Value)
                    : reportedOutput is { } outputReport ? NonNegative(totalTokens - outputReport) : null;
                input = reportedInput ?? derivedInput;
                output = reportedOutput ?? (input is { } inputCount ? NonNegative(totalTokens - inputCount) : null);
                if (Count("generationDurationMs") is { } duration && duration > 0 && output is { } tokens && tokens > 0)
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
        var dialog = new WebPageDialog(UiText.Get("Edit"), ReducedMotion);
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
