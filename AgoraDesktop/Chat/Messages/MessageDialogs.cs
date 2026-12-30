using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.LogicalTree;

using static AgoraDesktop.MessageFields;

namespace AgoraDesktop;

internal sealed class MessageDialogs(PageDialogs dialogs, Func<bool> reduced, Func<double> height,
    Func<string, string> modelName)
{
    internal async void ShowMessageInfo(StoredMessage row)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Message Info"), reduced());
        var lines = new StackPanel { Name = "MessageInfoList", Spacing = 8 };
        void Line(string text)
        {
            var line = new SelectableTextBlock { Text = text, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
            line.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("Muted")); lines.Children.Add(line);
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
            Line(UiText.Format("Model: %1$s", (string.IsNullOrEmpty(row.ModelName) ? UiText.Get("Unknown") : modelName(row.ModelName))));
            Line(UiText.Format("Input: %1$s", inputText));
            Line(UiText.Format("Output: %1$s", outputText));
            Line(UiText.Format("Average generation speed: %1$s", (speed is { } rate && double.IsFinite(rate)
                ? UiText.Format("~%1$s token/s", rate.ToString("F1", CultureInfo.CurrentCulture)) : "\u2014")));
        }
        dialog.Section.Children.Add(lines);
        var close = MaterialControls.DialogAction("Close", "CloseMessageInfo");
        close.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(close); dialog.Section.Children.Add(dialog.Footer);
        await dialogs.OpenAsync(dialog, close);
    }

    internal async Task<string?> EditMessageTextAsync(StoredMessage row)
    {
        var dialog = new MaterialPageDialog(UiText.Get("Edit"), reduced());
        var input = new MaterialTextField { Name = "MessageEditText", Text = StringValue(row.Payload.Element, "text"),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinLines = 6, MaxLines = 6, MinHeight = 120, MaxHeight = Math.Max(120, height() * .4),
            FontSize = 16, LineHeight = 25 };
        AutomationProperties.SetName(input, UiText.Get("Edit"));
        dialog.Section.Children.Add(input);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelMessageEdit");
        var save = MaterialControls.DialogAction("Save", "SaveMessageEdit");
        void Validate() => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        void Save() { if (save.IsEnabled) dialog.Dismiss(input.Text); }
        input.TextChanging += (_, _) => Validate(); Validate();
        input.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            { Save(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        cancel.Click += (_, _) => dialog.Dismiss(); save.Click += (_, _) => Save();
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save); dialog.Section.Children.Add(dialog.Footer);
        return await dialogs.OpenAsync(dialog, input);
    }
}
