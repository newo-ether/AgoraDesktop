using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Agora.Execution;
using static AgoraDesktop.TaskPresentation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class TaskEditor(ITaskWorkspace workspace, IToolSettingsHost surface, TaskNavigation navigation)
{
    internal void Open(ScheduledAgentTask? original)
    {
        if (surface.Closing || surface.DialogOpen) return;
        var draft = new TaskEditorDraft(original);
        string title = Get(original is null ? "New Task" : "Edit Task");
        var name = MaterialControls.TextField("TaskName", original?.Name);
        name.PlaceholderText = Get("Untitled task");
        name.FontSize = 13;
        name.LineHeight = 19;
        name.LetterSpacing = .25;
        var prompts = workspace.ReadSystemPrompts();
        string? active = workspace.ActivePromptId;
        string global = TaskString("Global Default (%1$s)", prompts.FirstOrDefault(p => p.Id == active)?.Title ?? Get("No system prompt"));
        string ModelLabel()
        {
            if (draft.Selection.Model.Length == 0) return Get("App Default");
            return workspace.Automation.TaskProviders.Resolve(draft.Selection) is { } model
                ? workspace.ReadModelNames().Label(model) : Get("Select an available model");
        }
        string SystemLabel() => prompts.FirstOrDefault(p => p.Id == draft.PromptId)?.Title ?? (draft.LegacyPrompt.Length > 0 ? draft.LegacyPrompt : global);
        string PromptLabel() => draft.Prompt.Length == 0 ? Get("What should this task do each run?") : draft.Prompt;
        Action? goBack = null;
        var page = new Page(title, () => goBack?.Invoke(), () => surface.ReducedMotion);
        var pickers = new MaterialPickers(surface, page);
        var dialogs = new TaskDialogs(surface, pickers);
        var save = SettingsControls.Action(RoundedIcons.Save, Get("Save"));
        save.Name = "SettingsEditorSave";
        page.HeaderActions.Children.Add(save);
        var run = new MaterialActionFab(RoundedIcons.PlayArrow, () => surface.ReducedMotion) { Name = "TaskRunNow" };
        page.Children.Add(new Grid { Height = 56, Margin = new Thickness(0, 0, 0, 16),
            VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Children = { run } });
        page.Body.Margin = new Thickness(24, 154, 24, 108);
        bool valid = true, submitting = false, running = false;
        bool Current() => surface.IsCurrent(page);
        bool CanEdit() => Current() && !submitting && !surface.DialogOpen;
        async Task<bool> Discard()
        {
            if (!CanEdit()) return false;
            if (!draft.HasChanges(name.Text)) return true;
            return await TaskDialogs.Confirm(surface.ReducedMotion, "Unsaved changes",
                Get("You have unsaved changes. Discard them?"), "Discard", "Keep editing").ShowAsync(surface.ShowAsync);
        }
        goBack = async () =>
        {
            if (!submitting && await Discard() && Current()) surface.ReturnToCategory("tasks");
        };
        void Refresh()
        {
            page.Heading.Text = string.IsNullOrWhiteSpace(name.Text) ? title : name.Text.Trim();
            save.IsEnabled = !submitting && valid && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(draft.Prompt);
            run.IsEnabled = save.IsEnabled && !running;
        }
        name.TextChanging += (_, _) => Refresh();
        var nameRow = Page.IconFieldRow("TaskNameField", RoundedIcons.Label, Get("Name"), name);
        name.Margin = new Thickness(0, 8, 0, 0);
        Button EditRow(string key, string caption, string icon, Func<string> read, Func<Task> edit)
        {
            var row = Page.Row(key, Get(caption), read(), icon, () => { }, compactLabels: false);
            var label = ((Grid)row.Content!).Children.OfType<StackPanel>().First().Children.OfType<TextBlock>().Last();
            label.MaxLines = 3;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Click += async (_, _) =>
            {
                if (!CanEdit()) return;
                await edit();
                if (!Current()) return;
                label.Text = read();
                Refresh();
            };
            return row;
        }
        var promptRow = EditRow("TaskPrompt", "Prompt", RoundedIcons.EditNote, PromptLabel, async () =>
        {
            var input = MaterialControls.TextField("TaskPromptText", draft.Prompt, true);
            input.PlaceholderText = Get("What should this task do each run?");
            input.FontSize = 13; input.LineHeight = 19; input.LetterSpacing = .25;
            input.MinLines = 4; input.MaxLines = 12;
            input.MaxHeight = Math.Min(262, Math.Max(110, surface.ClientHeight - 250));
            string? chosen = null;
            if (await pickers.ShowFieldDialogAsync("Prompt", input, () => chosen = input.Text,
                () => !string.IsNullOrWhiteSpace(input.Text), "Save") && Current() && chosen != null)
                draft.Prompt = chosen;
        });
        var modelRow = EditRow("TaskModel", "Model", RoundedIcons.Layers, ModelLabel, async () =>
        {
            var providers = workspace.Automation.TaskProviders;
            var names = workspace.ReadModelNames();
            var choices = workspace.ReadEnabledModels().Select(m => new TaskDialogs.TaskOption(m.Prefixed, names.Alias(m), names.ProviderName(m.Provider)))
                .Prepend(new("", Get("App Default")));
            if (await dialogs.TaskOptionsAsync("Model", choices, providers.Resolve(draft.Selection)) is { } model && Current())
                draft.Selection = providers.Select(model);
        });
        var systemRow = EditRow("TaskSystemPrompt", "System Prompt", RoundedIcons.Psychology, SystemLabel, async () =>
        {
            await navigation.SelectPromptAsync(draft.PromptId, picked =>
            {
                if (!Current()) return Task.CompletedTask;
                prompts = workspace.ReadSystemPrompts();
                draft.SelectPrompt(picked);
                return Task.CompletedTask;
            });
        });
        page.Body.Children.Add(Page.Group("Details", nameRow, promptRow, modelRow, systemRow));
        page.Body.Children.Add(new TaskScheduleEditor(surface, dialogs, pickers)
            .BuildSchedule(draft.Schedule, CanEdit, ok => { valid = ok; Refresh(); }));
        var history = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        // TaskEditorPage: TaskHistorySkeleton rows stand in until the previews have been read.
        history.Content = TaskHistorySkeletonGroup(surface.ReducedMotion);
        page.Body.Children.Add(history);
        AutomationHistory[]? shown = null;
        void RefreshHistory()
        {
            if (!Current()) return;
            AutomationHistory[] log;
            try { log = workspace.Automation.History.Where(h => h.Kind == "task" && h.SourceId == draft.Id).Reverse().ToArray(); }
            catch (Exception error)
            {
                if (shown == null) surface.Notice(error.Message);
                return;
            }
            if (shown is not null && shown.SequenceEqual(log)) return;
            shown = log;
            running = log.FirstOrDefault()?.Status == "claimed";
            run.SetLabel(Get(running ? "Running…" : "Run Now"), running);
            Refresh();
            _ = ShowHistoryAsync(log);
        }
        async Task ShowHistoryAsync(AutomationHistory[] log)
        {
            IReadOnlyDictionary<string, (StoredConversation Conversation, string Preview)>? previews = null;
            if (log.Length != 0)
            {
                try { previews = await workspace.ReadTaskPreviewsAsync(log); }
                catch (Exception error) { if (Current() && shown == log) surface.Notice(error.Message); }
                if (shown != log || !Current()) return;
            }
            var rows = log.Select(h =>
            {
                var data = previews?.GetValueOrDefault(h.ConversationId);
                return (Control)TaskHistoryRow(h, data?.Conversation, data?.Preview, () => shown == log && CanEdit(), Discard);
            }).ToArray();
            history.Content = Page.Group("History", rows.Length > 0 ? rows :
                [Page.Empty("TaskHistoryEmpty", UiText.Get("No runs yet"), UiText.Get("Run this task to create execution history."), RoundedIcons.History, compactLabels: false)]);
        }
        WhileVisible(history, RefreshHistory);

        async Task Submit(bool start)
        {
            if (!CanEdit() || !save.IsEnabled || (start && running)) return;
            submitting = true;
            Refresh();
            try
            {
                if (start || draft.Schedule.Enabled) ResolveTaskModel(workspace, draft.Selection);
                var saved = draft.Save(workspace.Automation, name.Text);
                if (!Current()) return;
                if (!start) surface.ReturnToCategory("tasks");
                else
                {
                    if (await workspace.RunTaskNowAsync(saved) is null && Current()) surface.Notice(Get("Running…"));
                    RefreshHistory();
                }
            }
            catch (Exception error) { if (Current()) surface.Notice(error.Message); }
            finally { submitting = false; if (Current()) Refresh(); }
        }
        save.Click += async (_, _) => await Submit(false);
        run.Click += async (_, _) => await Submit(true);
        surface.ShowEditor(page, "tasks", document: false);
        RefreshHistory();
    }

    private static StackPanel TaskHistorySkeletonGroup(bool reduced)
    {
        Control[] rows = [.. Enumerable.Range(0, 3).Select(index => (Control)TaskHistorySkeletonRow(index, reduced))];
        return Page.Group("History", rows);
    }

    private static Border TaskHistorySkeletonRow(int index, bool reduced)
    {
        var icon = new MaterialIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(RoundedIcons.History), VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(MaterialShimmer.Fill(index == 1 ? .52 : .68, 16, reduced));
        var supporting = new StackPanel { Spacing = 2 };
        supporting.Children.Add(MaterialShimmer.Fill(.44, 10, reduced));
        supporting.Children.Add(MaterialShimmer.Fill(index == 1 ? .92 : .8, 12, reduced));
        labels.Children.Add(supporting);
        var grid = new Grid { ColumnDefinitions = new("24,16,*,48") };
        grid.Children.Add(icon);
        Grid.SetColumn(labels, 2);
        grid.Children.Add(labels);
        var row = new Border { Padding = new Thickness(16), Child = grid };
        row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
        return row;
    }

    private Button TaskHistoryRow(AutomationHistory entry, StoredConversation? conversation, string? preview,
        Func<bool> current, Func<Task<bool>> discard)
    {
        var status = entry.Status switch
        {
            "claimed" => "Running…", "success" or "completed" => "Succeeded",
            "stopped" or "cancelled" => "Stopped", "failed" or "error" or "interrupted" => "Failed", _ => "Pending"
        };
        var more = MaterialControls.IconButton("TaskHistoryMore", Get("Options"), SettingsControls.Glyph(RoundedIcons.MoreVert), 48);
        more.Click += (_, e) =>
        {
            e.Handled = true;
            if (!current()) return;
            surface.ShowMenu(more, [new("DeleteExecution", Get("Delete"), RoundedIcons.Delete, async () =>
            {
                if (conversation is null || !current()) return;
                await navigation.DeleteHistoryAsync(conversation);
            }, Destructive: true)]);
        };
        var summary = Get(status) + " · " + TaskDate(entry.StartedAt);
        var excerpt = string.IsNullOrWhiteSpace(preview) ? entry.Detail : preview;
        var title = string.IsNullOrWhiteSpace(conversation?.Title) ? excerpt ?? Get(status) : conversation.Title;
        var row = Page.Row("TaskHistory", title, summary, RoundedIcons.History, async () =>
        {
            if (conversation is null || !current() || !await discard() || !current()) return;
            await navigation.OpenHistoryAsync(conversation);
        }, conversation is not null && entry.Status != "claimed" ? more : null, compactLabels: false);
        var labels = ((Grid)row.Content!).Children.OfType<StackPanel>().Single();
        var heading = (TextBlock)labels.Children[0];
        heading.MaxLines = 1;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var state = (TextBlock)labels.Children[1];
        state.FontSize = 11;
        state.LineHeight = 15;
        state.LetterSpacing = .5;
        if (status == "Succeeded") state.Bind(TextBlock.ForegroundProperty, state.GetResourceObservable("Primary"));
        if (!string.IsNullOrWhiteSpace(excerpt))
        {
            var text = new TextBlock { Name = "TaskHistoryPreview", Text = excerpt.Trim(), FontSize = 13, LineHeight = 19,
                MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
            text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("Muted"));
            labels.Children.Add(text);
        }
        return row;
    }
}
