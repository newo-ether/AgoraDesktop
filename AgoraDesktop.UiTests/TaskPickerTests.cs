using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class TaskPickerTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    public static async Task CheckTaskPickersAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        var directory = Directory.CreateTempSubdirectory("Agora-TaskPickers-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            bool reduced = width == 480;
            runtime.Settings.Update(root =>
            {
                root["themeMode"] = reduced ? "DARK" : "LIGHT";
                root["appLanguage"] = reduced ? "zh" : "en";
                root["reduceMotion"] = reduced;
                root["desktopAutoUpdateCheck"] = false;
            });
            var host = new MainWindow(runtime)
            {
                Width = width, MinWidth = width, Height = 760, ShowInTaskbar = false, ShowActivated = false
            };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new TaskPickerTests(host, provider);
                await test.UntilAsync(() => test.Lookup<Button>("ToolsButton") is { Bounds.Height: > 0 }, "composer ready");
                test.CheckTaskDraft(runtime.Automation);
                await test.TaskDateAsync();
                await test.TaskTimeAsync(reduced);
                await test.TaskEditorAsync(runtime);
            }
            finally { host.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private void CheckTaskDraft(AutomationStore store)
    {
        var original = store.SaveTaskEdit(null, new("draft", "Example", "first", "0 9 * * *", null, "",
            "legacy prompt", TimeZoneInfo.Local.Id, NativePayload: "{}"), DateTimeOffset.UtcNow);
        var editor = new TaskEditorDraft(original);
        var stale = new TaskEditorDraft(original);
        var unscheduled = new TaskEditorDraft(original with { Cron = "" });
        var sameDate = unscheduled.Schedule.Date;
        unscheduled.Schedule.Select(TaskScheduleDraft.Repeat.Once);
        unscheduled.Schedule.Date = sameDate;
        Check(unscheduled.HasChanges(original.Name), "selecting a one-shot on the default date is a draft change");
        var overlap = DateTimeOffset.Parse("2026-11-01T05:30:00Z");
        var eastern = new TaskScheduleDraft(original with { Cron = "", RunAt = overlap, TimeZone = "Eastern Standard Time" });
        Check(eastern.Time == new TimeOnly(1, 30) && eastern.RunAt == overlap,
            "reopening the first DST overlap keeps its original instant and zone");
        eastern.Date = new DateOnly(2026, 3, 8);
        eastern.Time = new TimeOnly(2, 30);
        bool gap = false;
        try { _ = eastern.Next(); }
        catch (ArgumentException) { gap = true; }
        Check(gap, "one-shot DST gaps are rejected instead of silently shifting the requested time");
        Check(!editor.HasChanges(" Example "), "Opening a task preserves the normalized name");
        editor.Prompt = "second";
        editor.SelectPrompt("selected");
        Check(editor.HasChanges("Example"), "Prompt edits require discard confirmation");
        editor.Save(store, "Example");
        editor.Schedule.Time = new TimeOnly(10, 15);
        editor.Save(store, "Example");
        var saved = store.Tasks.Single();
        Check(saved.Revision == original.Revision + 2 && saved.Cron == "15 10 * * *" &&
            saved.SystemPrompt == "" && saved.SystemPromptId == "selected" && saved.NativePayload == "{}" &&
            !editor.HasChanges("Example"), "Repeated task saves advance the revision and preserve native payloads");
        bool rejected = false;
        try { stale.Save(store, "Outdated"); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && stale.HasChanges("Outdated") && store.Tasks.Single() == saved,
            "A rejected edit keeps its unsaved draft and the latest persisted task");
    }

    private async Task TaskEditorAsync(DesktopRuntime runtime)
    {
        var store = runtime.Automation;
        if (!Find<Border>("Drawer").IsHitTestVisible) Click("DrawerToggle");
        await UntilAsync(() => Find<Button>("DrawerTasks").IsEffectivelyVisible, "tasks drawer action");
        Click("DrawerTasks");
        bool Settled() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        bool Listed() => Settled() && Lookup<Button>("SettingsTask") is { IsLoaded: true };
        bool Editing() => Settled() && Lookup<TextBox>("TaskName") is { IsLoaded: true };
        await UntilAsync(Listed, "task list mounted");
        var oldRow = Find<Button>("SettingsTask");
        Click("SettingsTask");
        await UntilAsync(Editing, "existing task editor");
        var firstName = Find<TextBox>("TaskName");
        var firstSave = Find<Button>("SettingsEditorSave");
        var before = store.Tasks.Single();
        firstName.Text = "Renamed";
        Click("TaskPrompt");
        await UntilAsync(() => Lookup<TextBox>("TaskPromptText") is { IsLoaded: true }, "prompt editor");
        Find<TextBox>("TaskPromptText").Text = "cancelled";
        var dialog = Find<MaterialPageDialog>("PageDialogLayer");
        dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await UntilAsync(() => Lookup<MaterialPageDialog>("PageDialogLayer") == null, "escape dismisses prompt");
        Click("SettingsEditorSave");
        firstSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(Listed, "save returns to tasks");
        var saved = store.Tasks.Single();
        Check(saved.Revision == before.Revision + 1 && saved.Name == "Renamed" && saved.Prompt == before.Prompt,
            "a double save writes only once and Escape leaves the original prompt intact");
        oldRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Listed() && Lookup<TextBox>("TaskName") == null, "a retired task card cannot open an old revision");
        Click("SettingsTask");
        await UntilAsync(Editing, "same task reopened");
        firstName.Text = "stale editor";
        firstSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var secondName = Find<TextBox>("TaskName");
        Check(secondName.Text == "Renamed" && store.Tasks.Single() == saved, "same-ID reopen rejects old callbacks");
        secondName.Text = "pending";
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("CancelTaskAction") is { IsLoaded: true }, "unsaved task confirmation");
        Click("CancelTaskAction");
        await UntilAsync(() => Lookup<MaterialPageDialog>("PageDialogLayer") == null, "keep editing");
        Check(secondName.Text == "pending" && store.Tasks.Single() == saved, "cancel keeps changes private to the editor");
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("ConfirmTaskAction") is { IsLoaded: true }, "discard confirmation");
        Click("ConfirmTaskAction");
        await UntilAsync(Listed, "discard returns to tasks");
        Check(store.Tasks.Single() == saved, "discard leaves the saved task unchanged");

        var selected = new DesktopModelReference("Task Provider", "test");
        void Add(string host)
        {
            runtime.SaveProvider(new(selected.Provider, Agora.Providers.ProviderProtocol.OpenAiChat,
                "https://" + host + "/v1", false, [selected.Model]));
            runtime.SetEnabledModels([selected]);
        }
        Add("original.example");
        async Task PickModel(Action? beforeChoice = null)
        {
            Click("SettingsTask");
            await UntilAsync(Editing, "reopen the task to pick a model");
            Click("TaskModel");
            await UntilAsync(() => Lookup<Button>("TaskChoice1") is { IsLoaded: true }, "model picker has one explicit provider");
            Check(Find<Button>("TaskChoice1").Tag as string == selected.Prefixed, "the model choice retains its qualified ID");
            await Snapshot("task-model");
            CheckModelRow(Find<Button>("TaskChoice1"));
            Check(Find<Button>("TaskChoice0") is MaterialRadioButton { MinHeight: 48 }, "App Default is a one-line option");
            beforeChoice?.Invoke();
            Click("TaskChoice1");
            await UntilAsync(() => Lookup<MaterialPageDialog>("PageDialogLayer") == null, "model picker closes");
            Click("SettingsEditorSave");
            await UntilAsync(Listed, "save model selection");
        }
        await PickModel(() =>
        {
            runtime.DeleteProvider(selected.Provider);
            Add("replacement.example");
        });
        var previous = store.Tasks.Single();
        Check(previous.Model == selected.Prefixed && store.TaskProviders.Resolve(previous.Selection) == null,
            "an already open picker does not authorize the replacement provider");
        await PickModel();
        var rebound = store.Tasks.Single();
        Check(previous.Model == rebound.Model && previous.Selection != rebound.Selection &&
            store.TaskProviders.Resolve(rebound.Selection) == selected.Prefixed,
            "explicit reselection of the same model ID binds only the new provider");
    }

    private async Task TaskDateAsync()
    {
        var today = new DateOnly(2027, 2, 17);
        var date = new MaterialPickers(window, window).PickDateAsync(today, false, today);
        await UntilAsync(() => Lookup<Border>("PageDialogSurface") is { Bounds.Height: > 0, Opacity: > .99 }, "date picker open");
        var surface = Find<Border>("PageDialogSurface");
        var actions = Find<Button>("SaveTaskField");
        var actionPosition = actions.TranslatePoint(default, surface);
        Check(surface.Bounds.Size == new Size(360, 568) && !Find<Button>("TaskDate16").IsEnabled &&
            Find<Button>("TaskDate17").IsEnabled, "fixed date surface and task-local past-date cutoff");
        var scroll = (ScrollViewer)surface.Child!;
        Check(scroll.Extent.Height <= scroll.Viewport.Height, "calendar fits without an extra scroll range");
        var staleDay = Find<Button>("TaskDate18");
        Click("TaskPickYear");
        await UntilAsync(() => Lookup<ScrollViewer>("TaskYearList")?.Offset.Y > 0, "current year scrolled into view");
        Check(Find<Button>("TaskYear2027").TranslatePoint(default, Find<ScrollViewer>("TaskYearList"))?.Y is > 0 and < 270,
            "year starts within the scroll viewport");
        Click("TaskYear2028");
        await UntilAsync(() => Lookup<Button>("TaskDate29") is { Bounds.Width: > 0 }, "leap day in selected year");
        Click("TaskDate29");
        staleDay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("TaskDateMode");
        await UntilAsync(() => Lookup<TextBox>("TaskDateInput") is { Bounds.Width: > 0 }, "date input open");
        var input = Find<TextBox>("TaskDateInput");
        Check(input.Text == new DateOnly(2028, 2, 29).ToString("d", MaterialPickers.TaskCalendarCulture()) && actions.TranslatePoint(default, surface) == actionPosition,
            "mode switch keeps the leap date and footer position");
        input.Text = "2027-02-29";
        await UntilAsync(() => !actions.IsEnabled, "invalid date disables save");
        input.Text = "2028-01-31";
        await UntilAsync(() => actions.IsEnabled, "valid ISO date enables save");
        input.Text = "2027-02-16";
        await UntilAsync(() => !actions.IsEnabled, "past date disables save");
        input.Text = "2029-03-21";
        await UntilAsync(() => actions.IsEnabled, "valid date enables save");
        Click("TaskDateMode");
        await UntilAsync(() => Lookup<Button>("TaskDate31") is { Bounds.Height: > 0 }, "calendar follows typed date");
        var afterAccept = Find<Button>("TaskDate31");
        Click("SaveTaskField");
        afterAccept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await date == new DateOnly(2029, 3, 21), "save commits the typed year, month and day");

        var yearly = new MaterialPickers(window, window).PickDateAsync(today, true, today);
        await UntilAsync(() => Lookup<Button>("TaskPickMonth") is { Bounds.Width: > 0 }, "annual month and day picker");
        Check(Lookup<Button>("TaskPickYear") == null && Find<Button>("TaskDate29").IsEnabled,
            "recurring annual tasks have no fixed year and allow leap day");
        Click("CancelTaskField");
        Check(await yearly == null, "cancel discards the draft");
    }

    private async Task TaskTimeAsync(bool reduced)
    {
        var time = new MaterialPickers(window, window).PickTimeAsync(new TimeOnly(9, 0), fullDay: !reduced);
        await UntilAsync(() => Lookup<Border>("PageDialogSurface") is { Bounds.Height: > 0, Opacity: > .99 }, "clock open");
        var hand = Find<Line>("TaskClockHand");
        var frames = new List<Point>();
        hand.PropertyChanged += (_, args) => { if (args.Property == Line.EndPointProperty) frames.Add(hand.EndPoint); };
        static bool CloseTo(Point value, Point target) => double.Hypot(value.X - target.X, value.Y - target.Y) < .1;
        bool Near(Point target) => CloseTo(hand.EndPoint, target);
        Check(Near(new Point(22, 126)), "clock positioned at nine");
        var staleHour = Find<Button>("TaskClock3");
        if (reduced) Click("TaskPm");
        void Tap(Point local)
        {
            var dial = Find<Canvas>("TaskClockFace");
            var point = dial.TranslatePoint(local, window)!.Value;
            var pointer = new Pointer(103, PointerType.Mouse, true);
            dial.RaiseEvent(new PointerPressedEventArgs(dial, pointer, window, point, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            dial.RaiseEvent(new PointerReleasedEventArgs(dial, pointer, window, point, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));
        }
        if (reduced) Click("TaskClock3");
        else Tap(new Point(191, 126));
        if (reduced)
            Check(Near(new Point(126, 22)), "reduced motion advances immediately to minutes");
        else
        {
            Check(Near(new Point(22, 126)), "hour selection starts at the displayed position");
            await UntilAsync(() => Near(new Point(126, 22)), "automatic transition to minutes");
            Check(frames.Count > 3 && frames.Any(point => CloseTo(point, new Point(191, 126))),
                "hour tap visits inner ring before moving to minutes");
        }
        await UntilAsync(() => Lookup<Button>("TaskClock3") == null, "hour labels leave the dial");
        staleHour.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Find<Button>("TaskTimeMinute").Content?.ToString() == "00", "retired hour ticks cannot write minutes");
        frames.Clear();
        if (reduced) Click("TaskClock15");
        else Tap(new Point(230, 126));
        if (!reduced) Check(Near(new Point(126, 22)), "minute tap begins without a jump");
        await UntilAsync(() => Near(new Point(230, 126)), "minute hand reaches fifteen");
        Check(reduced ? frames.Count == 1 : frames.Count > 1, "minute movement respects reduced motion");
        if (!reduced)
        {
            Click("TaskTimeHour");
            await UntilAsync(() => hand.EndPoint.X < 224, "switching unit begins moving the hand");
            var before = hand.EndPoint;
            Click("TaskTimeMinute");
            Check(Near(before), "interrupting a switch continues from the current angle and radius");
            await UntilAsync(() => Near(new Point(230, 126)), "interrupted switch returns to minutes");
        }
        var lateMinute = Find<Button>("TaskClock30");
        Click("SaveTaskField");
        lateMinute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await time == new TimeOnly(15, 15), "12-hour PM and 24-hour inner ring map to the same result");
    }
}
