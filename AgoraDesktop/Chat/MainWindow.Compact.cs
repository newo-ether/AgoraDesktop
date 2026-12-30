using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed record CompactOptions(OpenAiChatConfiguration Configuration, int Retain, string Prompt, bool Preserve);

    private async Task ConfigureCompactAsync()
    {
        if (_configuration is not { } configuration || _pageDialog != null || _windowClosed || _closingRuntime) return;
        var id = _conversationId;
        var epoch = _selectionEpoch;
        CompactOptions? options = null;
        var dialog = new CompactDialog(this, Shell, _runtime, configuration.Model, choice =>
        {
            if (!CurrentPage(id, epoch)) return;
            var selected = _runtime.CompactConfiguration(configuration, choice.Model, choice.PreserveSystemPrompt);
            _runtime.SaveCompactDialog(choice.Prompt, choice.RetainCount, choice.PreserveSystemPrompt,
                choice.Model == configuration.Model ? null : choice.Model);
            options = new CompactOptions(selected, choice.RetainCount, choice.Prompt, choice.PreserveSystemPrompt);
        });
        if (await OpenPageDialogAsync(dialog) == "compact" && options != null && CurrentPage(id, epoch))
            await RunCompactAsync(id, options);
    }

    private async Task RunCompactAsync(string id, CompactOptions options, StoredMessage? replace = null)
    {
        var epoch = _selectionEpoch;
        bool Current() => CurrentPage(id, epoch);
        if (!Current()) return;
        try
        {
            var run = await Task.Run(() => _runtime.CompactAsync(id, options.Configuration, options.Retain, options.Prompt,
                options.Preserve, expectedReplacement: replace));
            if (run is null)
            {
                if (!Current()) return;
                var hasHistory = _graph?.Messages.Count > 0;
                Notice(UiText.Get(hasHistory ? "Wait for the current generation to finish" : "Open a conversation first"));
                return;
            }
            if (Current()) await ReloadAsync();
            var result = await run.Completion;
            if (!Current()) return;
            if (!result.Persisted) Notice(UiText.Get("Compact could not be saved. Recovery is required."));
            await ReloadAsync();
        }
        catch (CompactCapacityException error) { if (Current()) Notice(error.Message); }
        catch (Exception error) { if (Current()) Notice(UiText.Detail(UiText.Get("Compact failed"), error.GetType().Name)); }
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
            options.Prompt, preserve), row);
    }

    private async Task DeleteCompactAsync(StoredMessage row)
    {
        long epoch = _selectionEpoch;
        var dialog = new MaterialPageDialog(UiText.Get("Delete compact message?"), ReducedMotion);
        var body = new TextBlock { Text = UiText.Get("Only this compact message will be deleted."), FontSize = 13, LineHeight = 19,
            LetterSpacing = .25, TextWrapping = TextWrapping.Wrap };
        body.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        var failure = new TextBlock { Text = UiText.Get("Failed"), FontSize = 13, LineHeight = 19, LetterSpacing = .25, IsVisible = false };
        failure.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        dialog.Section.Children.Add(body); dialog.Section.Children.Add(failure);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelDeleteCompact");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmDelete");
        confirm.Bind(ForegroundProperty, this.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!dialog.CanDismiss || !dialog.Section.IsHitTestVisible || _pageDialog != dialog ||
                !CurrentPage(row.ConversationId, epoch)) return;
            dialog.CanDismiss = false; cancel.IsEnabled = confirm.IsEnabled = false;
            failure.IsVisible = false;
            confirm.Content = new MaterialCircularProgress(20, 3, ReducedMotion);
            try
            {
                // Compose deletes a Compact boundary with beginTreeMutation(scrollToTarget = false):
                // the cover still runs, but the viewport keeps its position and only waits for the
                // layout signature to stabilize.
                await CoverConversationMutationAsync(async () =>
                {
                    await _runtime.DeleteCompactAsync(row.ConversationId, row.Id, expected: row);
                    dialog.CanDismiss = true; dialog.Dismiss();
                    if (CurrentPage(row.ConversationId, epoch)) await ReloadAsync();
                }, CoverLayoutSample);
            }
            catch
            {
                if (_pageDialog != dialog) return;
                dialog.CanDismiss = true;
                if (!CurrentPage(row.ConversationId, epoch)) { dialog.Dismiss(); return; }
                cancel.IsEnabled = confirm.IsEnabled = true;
                failure.IsVisible = true;
                confirm.Content = new TextBlock { Text = UiText.Get("Retry"), FontSize = 13, LineHeight = 18,
                    FontWeight = FontWeight.Medium, LetterSpacing = .1 };
                Avalonia.Automation.AutomationProperties.SetName(confirm, UiText.Get("Retry"));
            }
        };
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await OpenPageDialogAsync(dialog, cancel);
    }

    private Control CompactRow(StoredMessage row)
    {
        var actions = MessageButton("CompactActions", UiText.Get("Compact actions"), MoreGeometry);
        var pill = new CompactPillView(row, actions, ReducedMotion);
        actions.Click += (_, e) =>
        {
            e.Handled = true;
            var displayed = pill.Row;
            long epoch = _selectionEpoch;
            bool Current() => CurrentPage(displayed.ConversationId, epoch) &&
                pill.IsAttachedToVisualTree() && pill.Row == displayed && _path?.Selected.Contains(displayed) == true;
            if (!Current()) return;
            bool idle = !CompactPillView.Running(displayed) && _graph?.Runs.Any(run => run.IsLive) == false;
            OpenMessageMenu(actions,
            [
                new("RecompactMenu", UiText.Get("Recompact"), RefreshGeometry,
                    async () => { if (Current()) await RecompactAsync(displayed); }, idle && _configuration is not null),
                new("DeleteCompactMenu", UiText.Get("Delete"), DeleteGeometry,
                    async () => { if (Current()) await DeleteCompactAsync(displayed); }, idle, true)
            ]);
        };
        pill.Click += (_, _) =>
        {
            if (pill.IsAttachedToVisualTree() && _path?.Selected.Contains(pill.Row) == true)
                ShowCompactDetails(pill.Row);
        };
        return pill;
    }

    // A compact checkpoint that only extends the summary keeps the mounted pill, so its
    // spinner, hover and width transition survive. The web CompactPill animates only on
    // presentation or label changing, never on the same running state.
    private bool UpdateCompactTail(MessageEntrance entrance, StoredMessage row)
    {
        if (!row.Id.StartsWith("compact_", StringComparison.Ordinal) ||
            entrance.Child is not CompactPillView pill) return false;
        pill.Update(row, ReducedMotion);
        return true;
    }

    private void ShowCompactDetails(StoredMessage row)
    {
        DetailLayer.Open(UiText.Get("Context Compact"));
        DetailContent.Children.Add(new CompactDetails(row, ReducedMotion));
    }

    private void RefreshCompactDetails(StoredMessage[] path)
    {
        if (!DetailLayer.IsOpen || DetailContent.Children.FirstOrDefault() is not CompactDetails details)
            return;
        if (path.FirstOrDefault(row => row.Id == details.MessageId) is { } current) details.Update(current);
        else DetailLayer.HideDetails();
    }
}
