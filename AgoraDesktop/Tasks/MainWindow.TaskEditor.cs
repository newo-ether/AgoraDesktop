using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Page = AgoraDesktop.DesktopSettingsPage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private void EditTask(ScheduledAgentTask? original)
    {
        if (_settingsNavigation is null || _settingsDestination != "tasks") return;
        string id = original?.Id ?? Guid.NewGuid().ToString("N");
        string title = Get(original is null ? "New Task" : "Edit Task");
        var name = MaterialControls.TextField("TaskName", original?.Name);
        name.PlaceholderText = Get("Untitled task");
        name.FontSize = 13;
        name.LineHeight = 19;
        name.LetterSpacing = .25;
        string prompt = original?.Prompt ?? "";
        string model = original?.Model ?? "";
        string? promptId = original?.SystemPromptId;
        string legacy = original?.SystemPrompt ?? "";
        var schedule = new TaskScheduleDraft(original);
        var prompts = _runtime.ReadSystemPrompts();
        string? active = _runtime.Settings.Read().Element.TryGetProperty("activeSystemPromptId", out var value) ? value.GetString() : null;
        string global = TaskString("Global Default (%1$s)", prompts.FirstOrDefault(p => p.Id == active)?.Title ?? Get("No system prompt"));
        string ModelLabel() => model.Length == 0 ? Get("App Default") : _runtime.ReadModelNames().Label(model);
        string SystemLabel() => prompts.FirstOrDefault(p => p.Id == promptId)?.Title ?? (legacy.Length > 0 ? legacy : global);
        string PromptLabel() => prompt.Length == 0 ? Get("What should this task do each run?") : prompt;
        Action? goBack = null;
        var page = new Page(title, () => goBack?.Invoke(), () => ReducedMotion);
        var save = SettingsControls.Action(RoundedIcons.Save, Get("Save"));
        save.Name = "SettingsEditorSave";
        page.HeaderActions.Children.Add(save);
        var run = new MaterialActionFab(RoundedIcons.PlayArrow, () => ReducedMotion) { Name = "TaskRunNow" };
        page.Children.Add(new Grid { Height = 56, Margin = new Thickness(0, 0, 0, 16),
            VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Children = { run } });
        page.Body.Margin = new Thickness(24, 154, 24, 108);
        bool valid = true, submitting = false, running = false;
        (string, string, string, string?, string, string, DateOnly, TimeOnly, bool) State() =>
            (name.Text?.Trim() ?? "", prompt, model, promptId, legacy, schedule.Cron, schedule.Date, schedule.Time, schedule.Enabled);
        var baseline = State();
        var persisted = original;
        async Task<bool> Discard()
        {
            if (baseline == State()) return true;
            return await TaskConfirmAsync("Unsaved changes", Get("You have unsaved changes. Discard them?"), "Discard", "Keep editing");
        }
        goBack = async () =>
        {
            if (!submitting && await Discard() && _settingsPage == page) NavigateSettings("tasks");
        };
        void Refresh()
        {
            page.Heading.Text = string.IsNullOrWhiteSpace(name.Text) ? title : name.Text.Trim();
            save.IsEnabled = !submitting && valid && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(prompt);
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
            row.Click += async (_, _) => { await edit(); label.Text = read(); Refresh(); };
            return row;
        }
        var promptRow = EditRow("TaskPrompt", "Prompt", RoundedIcons.EditNote, PromptLabel, async () =>
        {
            var input = MaterialControls.TextField("TaskPromptText", prompt, true);
            input.PlaceholderText = Get("What should this task do each run?");
            input.FontSize = 13; input.LineHeight = 19; input.LetterSpacing = .25;
            input.MinLines = 4; input.MaxLines = 12;
            input.MaxHeight = Math.Min(262, Math.Max(110, ClientSize.Height - 250));
            if (await ShowFieldDialogAsync("Prompt", input, () => !string.IsNullOrWhiteSpace(input.Text), "Save"))
                prompt = input.Text!;
        });
        var modelRow = EditRow("TaskModel", "Model", RoundedIcons.Layers, ModelLabel, async () =>
        {
            var names = _runtime.ReadModelNames();
            var choices = _runtime.ReadEnabledModels().Select(m => new TaskOption(m.Prefixed, names.Alias(m), m.Provider))
                .Prepend(new("", Get("App Default")));
            model = await TaskOptionsAsync("Model", choices, model) ?? model;
        });
        var systemRow = EditRow("TaskSystemPrompt", "System Prompt", RoundedIcons.Psychology, SystemLabel, async () =>
        {
            var choices = prompts.Select(p => new TaskOption(p.Id, p.Title)).Prepend(new("", global));
            if (await TaskOptionsAsync("System Prompt", choices, promptId ?? "", confirm: true) is { } picked)
            {
                promptId = picked.Length == 0 ? null : picked;
                legacy = "";
            }
        });
        page.Body.Children.Add(Page.Group("Details", nameRow, promptRow, modelRow, systemRow));
        page.Body.Children.Add(TaskScheduleEditor(schedule, ok => { valid = ok; Refresh(); }));
        var history = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        // TaskEditorPage: TaskHistorySkeleton rows stand in until the previews have been read.
        history.Content = TaskHistorySkeletonGroup(ReducedMotion);
        page.Body.Children.Add(history);
        AutomationHistory[]? shown = null;
        void RefreshHistory()
        {
            var log = _runtime.Automation.History.Where(h => h.Kind == "task" && h.SourceId == id).Reverse().ToArray();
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
                try { previews = await Task.Run(() => _runtime.Store.ReadTaskPreviews(log.Select(h => h.ConversationId))); }
                catch (Exception error) { if (_settingsPage == page) Notice(error.Message); }
                if (shown != log || _settingsPage != page) return;
            }
            var rows = log.Select(h =>
            {
                var data = previews?.GetValueOrDefault(h.ConversationId);
                return (Control)TaskHistoryRow(h, data?.Conversation, data?.Preview, Discard);
            }).ToArray();
            history.Content = Page.Group("History", rows.Length > 0 ? rows :
                [Page.Empty("TaskHistoryEmpty", "No runs yet", "Run this task to create execution history.", RoundedIcons.History, compactLabels: false)]);
        }
        WhileVisible(history, RefreshHistory);
        RefreshHistory();

        async Task Submit(bool start)
        {
            if (!save.IsEnabled || _settingsPage != page || (start && running)) return;
            submitting = true;
            Refresh();
            try
            {
                if (start || schedule.Enabled) ResolveTaskModel(model);
                var task = new ScheduledAgentTask(id, name.Text!.Trim(), prompt, schedule.Cron, schedule.RunAt, model, legacy,
                    schedule.Zone.Id, schedule.Enabled, NativePayload: original?.NativePayload, SystemPromptId: promptId);
                persisted = _runtime.Automation.SaveTaskEdit(persisted, task, DateTimeOffset.UtcNow);
                baseline = State();
                if (!start) NavigateSettings("tasks");
                else
                {
                    if (await _runtime.RunTaskNowAsync(id) is null) Notice(Get("Running…"));
                    RefreshHistory();
                }
            }
            catch (Exception error) { Notice(error.Message); }
            finally { submitting = false; Refresh(); }
        }
        save.Click += async (_, _) => await Submit(false);
        run.Click += async (_, _) => await Submit(true);
        _managementParent = "tasks";
        _settingsDestination = "management-editor";
        _settingsPage = page;
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
    }

    private static StackPanel TaskHistorySkeletonGroup(bool reduced)
    {
        Control[] rows = [.. Enumerable.Range(0, 3).Select(index => (Control)TaskHistorySkeletonRow(index, reduced))];
        return Page.Group("History", rows);
    }

    private static Border TaskHistorySkeletonRow(int index, bool reduced)
    {
        var icon = new WebIcon { Width = 24, Height = 24, Data = StreamGeometry.Parse(RoundedIcons.History), VerticalAlignment = VerticalAlignment.Center };
        icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));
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

    private Button TaskHistoryRow(AutomationHistory entry, StoredConversation? conversation, string? preview, Func<Task<bool>> discard)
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
            OpenMessageMenu(more, [new("DeleteExecution", Get("Delete"), RoundedIcons.Delete, async () =>
            {
                if (conversation is null) return;
                await DeleteConversationAsync(conversation);
            }, Destructive: true)]);
        };
        var summary = Get(status) + " · " + TaskDate(entry.StartedAt);
        var excerpt = string.IsNullOrWhiteSpace(preview) ? entry.Detail : preview;
        var title = string.IsNullOrWhiteSpace(conversation?.Title) ? excerpt ?? Get(status) : conversation.Title;
        var row = Page.Row("TaskHistory", title, summary, RoundedIcons.History, async () =>
        {
            if (conversation is null || !await discard()) return;
            CloseSettings();
            await OpenConversationAsync(conversation);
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
