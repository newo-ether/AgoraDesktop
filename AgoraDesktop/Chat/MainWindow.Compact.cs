using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private async Task ConfigureCompactAsync()
    {
        if (_configuration is null) return;
        var id = _conversationId;
        var options = await CompactDialogAsync(_configuration);
        if (options is not null) await RunCompactAsync(id, options);
    }

    private async Task RunCompactAsync(string id, CompactOptions options, string? replace = null)
    {
        try
        {
            var run = await Task.Run(() => _runtime.CompactAsync(id, options.Configuration, options.Retain, options.Prompt,
                options.Preserve, replaceMessageId: replace));
            if (run is null) { Notice("There is no older context to compact, or this conversation is busy."); return; }
            await ReloadAsync();
            var result = await run.Completion;
            if (!result.Persisted) Notice("Compact could not be saved. Recovery is required.");
            await ReloadAsync();
        }
        catch (Exception error) { Notice("Compact failed: " + error.GetType().Name); }
    }

    private async Task RecompactAsync(StoredMessage row)
    {
        if (_configuration is not { } configuration) return;
        var settings = _runtime.Settings.Read().Element;
        string Read(string key, string fallback) => settings.TryGetProperty(key, out var value) ? value.GetString() ?? fallback : fallback;
        var model = Read("contextCompactModel", configuration.Model);
        bool preserve = _runtime.ReadContextOptions().PreserveSystemPrompt;
        OpenAiChatConfiguration selected;
        try { selected = _runtime.CompactConfiguration(configuration, model, preserve); }
        catch (InvalidOperationException error) { Notice(UiText.Get(error.Message)); return; }
        await RunCompactAsync(row.ConversationId, new CompactOptions(selected,
            settings.TryGetProperty("contextCompactRetainCount", out var retain) ? retain.GetInt32() : 8,
            Read("contextCompactPrompt", "Summarize the older conversation accurately for later continuation."),
            preserve), row.Id);
    }

    private async Task DeleteCompactAsync(StoredMessage row)
    {
        var dialog = new WebPageDialog("Delete compact message?", ReducedMotion);
        var body = new TextBlock { Text = "Only this compact message will be deleted.", FontSize = 13, LineHeight = 19,
            LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = "Failed", FontSize = 13, LineHeight = 19, LetterSpacing = .25, IsVisible = false };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = PageDialogAction("Cancel", "CancelDeleteCompact");
        var confirm = PageDialogAction("Delete", "ConfirmDelete");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss) return;
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            failure.IsVisible = false;
            confirm.Content = new WebCircularProgress(20, 3, ReducedMotion);
            try
            {
                await _runtime.DeleteCompactAsync(row.ConversationId, row.Id);
                dialog.CanDismiss = true; dialog.Dismiss();
                await ReloadAsync();
            }
            catch
            {
                dialog.CanDismiss = true; cancel.IsEnabled = confirm.IsEnabled = true;
                failure.IsVisible = true;
                confirm.Content = new TextBlock { Text = "Retry", FontSize = 13, LineHeight = 18,
                    FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                Avalonia.Automation.AutomationProperties.SetName(confirm, "Retry");
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
    }

    private Control CompactRow(StoredMessage row, string text)
    {
        var state = row.Status switch
        {
            StoredMessageStatus.Success => "Context Compact",
            StoredMessageStatus.Stopped => "Compact stopped",
            StoredMessageStatus.Error => "Compact error",
            _ => "Compacting context\u2026"
        };
        bool running = row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("32,7,*,7,32"), MinHeight = 42 };
        Control mark = running ? new WebCircularProgress(18, 2, ReducedMotion) : ChatIcon(row.Status switch
        {
            StoredMessageStatus.Error => "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-2h2v2zm0-4h-2V7h2v6z",
            StoredMessageStatus.Stopped => "F0 M8,16h8V8H8V16z M12,2C6.48,2,2,6.48,2,12s4.48,10,10,10s10-4.48,10-10S17.52,2,12,2L12,2z",
            _ => "M8 19h3v3h2v-3h3l-4-4-4 4zM16 4h-3V1h-2v3H8l4 4 4-4zM4 9v2h16V9H4zM4 12h16v2H4z"
        }, 18);
        mark.Name = "CompactMark";
        header.Children.Add(new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center,
            Children = { mark } });
        var label = new TextBlock { Text = state, FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 2); header.Children.Add(label);
        var actions = MessageButton("CompactActions", "Compact actions", MoreGeometry);
        actions.Classes.Add("compactAction");
        Grid.SetColumn(actions, 4); header.Children.Add(actions);
        actions.Click += (_, e) =>
        {
            e.Handled = true;
            bool idle = !running && _graph?.Runs.Any(run => run.IsLive) == false;
            OpenMessageMenu(actions,
            [
                new("RecompactMenu", "Recompact", RefreshGeometry, async () => await RecompactAsync(row), idle && _configuration is not null),
                new("DeleteCompactMenu", "Delete", DeleteGeometry, async () => await DeleteCompactAsync(row), idle, true)
            ]);
        };
        var pill = new Button { Name = "CompactPill", Content = header, Classes = { "preview" },
            CornerRadius = new CornerRadius(100), Padding = new Thickness(7, 0), MinHeight = 42,
            Margin = new Thickness(0, 8), HorizontalAlignment = HorizontalAlignment.Center };
        if (row.Status == StoredMessageStatus.Error) pill.Classes.Add("compactError");
        pill.Bind(BackgroundProperty, this.GetResourceObservable(row.Status == StoredMessageStatus.Error ? "CompactErrorFill" : "Selection"));
        pill.Bind(ForegroundProperty, this.GetResourceObservable(row.Status == StoredMessageStatus.Error ? "CompactErrorInk" : "OnSelection"));
        pill.Click += (_, _) => ShowTextDetails("Compact", text);
        return pill;
    }
}
