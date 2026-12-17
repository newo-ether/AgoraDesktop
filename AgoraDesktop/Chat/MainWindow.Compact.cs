using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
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
            if (run is null)
            {
                var hasHistory = await Task.Run(() => _runtime.Store.ReadSnapshot(id)?.Messages.Count > 0);
                Notice(UiText.Get(hasHistory ? "Wait for the current generation to finish" : "Open a conversation first"));
                return;
            }
            await ReloadAsync();
            var result = await run.Completion;
            if (!result.Persisted) Notice("Compact could not be saved. Recovery is required.");
            await ReloadAsync();
        }
        catch (CompactCapacityException error) { Notice(error.Message); }
        catch (Exception error) { Notice("Compact failed: " + error.GetType().Name); }
    }

    private async Task RecompactAsync(StoredMessage row)
    {
        if (_configuration is not { } configuration) return;
        var options = _runtime.ReadContextOptions();
        var model = options.Model ?? configuration.Model;
        bool preserve = options.PreserveSystemPrompt;
        OpenAiChatConfiguration selected;
        try { selected = _runtime.CompactConfiguration(configuration, model, preserve); }
        catch (InvalidOperationException error) { Notice(UiText.Get(error.Message)); return; }
        await RunCompactAsync(row.ConversationId, new CompactOptions(selected, options.RetainCount,
            options.Prompt, preserve), row.Id);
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
        var cancel = MaterialControls.DialogAction("Cancel", "CancelDeleteCompact");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmDelete");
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

    private static bool CompactRunning(StoredMessage row) =>
        row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error);

    private Control CompactRow(StoredMessage row)
    {
        var state = row.Status switch
        {
            StoredMessageStatus.Success => "Context Compact",
            StoredMessageStatus.Stopped => "Compact stopped",
            StoredMessageStatus.Error => "Compact error",
            _ => "Compacting context\u2026"
        };
        bool running = CompactRunning(row);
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
        var label = new TextBlock { Text = UiText.Get(state), FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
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
        var pill = new MaterialButton { Name = "CompactPill", Content = header, CornerRadius = new CornerRadius(100), Padding = new Thickness(7, 0), MinHeight = 42,
            Margin = new Thickness(0, 8), HorizontalAlignment = HorizontalAlignment.Center };
        if (row.Status == StoredMessageStatus.Error) pill.Classes.Add("compactError");
        pill.Bind(BackgroundProperty, this.GetResourceObservable(row.Status == StoredMessageStatus.Error ? "CompactErrorFill" : "Selection"));
        pill.Bind(ForegroundProperty, this.GetResourceObservable(row.Status == StoredMessageStatus.Error ? "CompactErrorInk" : "OnSelection"));
        pill.Click += (_, _) => ShowCompactDetails(row);
        return pill;
    }

    private sealed class CompactDetails : StackPanel
    {
        public string MessageId { get; }
        private bool _waiting;
        private readonly MarkdownView _markdown = new(true);
        private readonly TextBlock _pending = new()
        {
            Name = "CompactPending", Text = UiText.Get("Context compacting…"), IsHitTestVisible = false,
            FontSize = 13, LineHeight = 20.9, Margin = new Thickness(0, 8, 0, 0), Opacity = 0
        };
        private readonly TextBlock _error = new()
        {
            Name = "CompactDetailError", TextWrapping = TextWrapping.Wrap, Opacity = .55,
            FontSize = 16, LineHeight = 24, Margin = new Thickness(0, 8, 0, 4)
        };

        public CompactDetails(StoredMessage row, bool reducedMotion)
        {
            MessageId = row.Id;
            _pending.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
            _error.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
            if (!reducedMotion)
                _pending.Transitions = new Transitions { new DoubleTransition
                    { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) } };
            Children.Add(new Grid { Children = { _markdown, _pending } });
            Children.Add(_error);
            _pending.Loaded += (_, _) => _pending.Opacity = _waiting ? 1 : 0;
            Update(row);
        }

        public void Update(StoredMessage row)
        {
            var payload = row.Payload.Element;
            string text = StringValue(payload, "text");
            bool running = CompactRunning(row);
            bool waiting = running && string.IsNullOrWhiteSpace(text);
            _waiting = waiting;
            if (_pending.IsLoaded) _pending.Opacity = waiting ? 1 : 0;
            _markdown.Update(text, running);
            _error.Text = StringValue(payload, "statusDetail", StringValue(payload, "error", UiText.Get("Generation failed")));
            _error.IsVisible = row.Status == StoredMessageStatus.Error && !string.IsNullOrWhiteSpace(_error.Text);
        }
    }

    private void ShowCompactDetails(StoredMessage row)
    {
        BeginDetails(UiText.Get("Context Compact"));
        DetailContent.Children.Add(new CompactDetails(row, ReducedMotion));
    }

    private void RefreshCompactDetails(StoredMessage[] path)
    {
        if (!DetailLayer.IsVisible || _detailClosing || DetailContent.Children.FirstOrDefault() is not CompactDetails details)
            return;
        if (path.FirstOrDefault(row => row.Id == details.MessageId) is { } current) details.Update(current);
        else HideDetails();
    }
}
