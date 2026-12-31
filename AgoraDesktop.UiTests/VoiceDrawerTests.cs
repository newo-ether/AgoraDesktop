using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class VoiceDrawerTests
{
    private static readonly StoredConversation Pin = new("pin", "Pinned topic", null, 1, 1,
        payload: new JsonObjectPayload("""{"isPinned":true}"""));
    private static readonly StoredConversation Ordinary = new("normal", "Topic by title", null, 2, 2);

    internal static async Task RunAsync(MainWindow window)
    {
        var editor = window.FindControl<ChatComposer>("ComposerHost")!.Session;
        var state = new VoiceEditorState(editor, Model, false, true);
        var initial = new VoicePage(state, "id", null, false, false, true, false, false);
        var draft = initial.Snapshot()!;
        Check(initial.CanConnect && initial.CanSubmit && initial.Matches(draft),
            "Voice draft binds the currently mounted editor");
        Check(!(state with { Model = "changed" }).Matches(draft) && !(state with { Queued = true }).Matches(draft) &&
              !(state with { TextEmpty = false }).Matches(draft) && !(initial with { Closed = true }).Matches(draft) &&
              !(initial with { Transitioning = true }).Matches(draft) && !(initial with { Configured = false }).Matches(draft),
            "Voice rejects stale model, queue, text, page, navigation and configuration");
        var admitted = initial with { Locked = true };
        var talking = initial with { LiveRun = "live" };
        Check(admitted.Matches(draft) && !admitted.CanSubmit && admitted.Snapshot() == null &&
            !talking.CanConnect && !talking.CanSubmit && talking.Matches(draft),
            "Voice freeze accepts its own submit lease while interruption still needs a settled run");
        await SearchAsync(window);
        await DeleteSelectedAsync(window);
        await CommandsAsync();
    }

    private static async Task SearchAsync(MainWindow window)
    {
        var search = new TextBox { Text = "topic" };
        var list = new DrawerList();
        var catalog = new ChatCatalog([Pin, Ordinary], new HashSet<string>());
        DrawerPage Current() => new(catalog, Pin.Id, true, true, false);
        var view = new DrawerView(window, list, new ScrollViewer(), search, new TextBlock(), Current);
        int reads = 0, published = 0, errors = 0;
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        IReadOnlyList<HistoryHit> Find(string query, CancellationToken token)
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                running.SetResult();
                if (!resume.Wait(Limit)) throw new TimeoutException();
                return [];
            }
            return Enumerable.Range(0, 3).Select(i => new HistoryHit(Pin.Id, i.ToString(),
                $"A topic {i}", StoredMessageRole.User)).ToArray();
        }
        using var history = new DrawerHistory(view, Find,
            _ => { }, () => { }, _ => errors++);
        var previous = history.SearchAsync("topic", () => published++);
        try
        {
            await running.Task.WaitAsync(Limit);
            await history.SearchAsync("topic", () => published++).WaitAsync(Limit);
        }
        finally { resume.Set(); }
        await previous.WaitAsync(Limit);
        Check(published == 1 && errors == 0 && list.TryGetTop("search:2:pin", out _) &&
            list.TryGetTop("search:2:normal", out _) && !list.TryGetTop("search:1:pin", out _),
            "Only the latest identical drawer query publishes, preserving title-only matches");
        Check(list.Children.OfType<Button>().Select(row => ((StackPanel)row.Content!).Children.Count)
            .SequenceEqual([3, 1]), "Drawer keeps two snippets alongside a title-only result");
        var pending = history.SearchAsync("topic", () => published++);
        search.Text = "";
        using var drawer = new ConversationDrawer(view, history, _ => { }, (_, _) => { }, _ => null, () => { }, () => { });
        drawer.Render();
        await pending.WaitAsync(Limit);
        Check(list.TryGetTop(Pin.Id, out var pinned) && list.TryGetTop(Ordinary.Id, out var normal) &&
            pinned < normal && published == 1 && reads == 2, "Clearing history cancels debounce and restores pinned order");
        search.Text = "topic";
        var final = history.SearchAsync("topic", () => published++);
        drawer.Dispose();
        await final.WaitAsync(Limit);
        Check(reads == 2 && published == 1, "Closing the drawer owner cancels its outstanding history query");
    }

    private static async Task DeleteSelectedAsync(MainWindow window)
    {
        var list = new DrawerList();
        var catalog = new ChatCatalog([Pin, Ordinary], new HashSet<string>());
        string selected = Pin.Id;
        var view = new DrawerView(window, list, new ScrollViewer(), new TextBox(), new TextBlock(),
            () => new DrawerPage(catalog, selected, false, true, false));
        using var history = new DrawerHistory(view, (_, _) => [], _ => { }, () => { }, _ => { });
        using var drawer = new ConversationDrawer(view, history, _ => { }, (_, _) => { }, _ => null, () => { }, () => { });
        drawer.Render();
        Check(list.TryGetTop(Pin.Id, out _), "Selected pinned conversation starts in the drawer");
        // No store notification arrives after the selection changes. A cover only runs its mutation.
        var commands = new DrawerCommands((_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            _ => Task.CompletedTask, _ => false, () => selected,
            () => { selected = ""; drawer.Render(); },
            () =>
            {
                catalog = new ChatCatalog([Ordinary], new HashSet<string>());
                drawer.Render();
                return Task.CompletedTask;
            }, _ => { });
        await commands.DeleteAndRefreshAsync(Pin, () => { }, apply => apply());
        Check(selected == "" && !list.TryGetTop(Pin.Id, out _) && list.TryGetTop(Ordinary.Id, out var top) &&
            top == 0 && list.Children.OfType<ConversationRow>().Single().Tag as string == Ordinary.Id,
            "Deleting the selected chat removes its row and empty pinned group without a later notification");
    }

    private static async Task CommandsAsync()
    {
        bool submitting = true, cleared = false, expectedPin = false;
        string selected = Pin.Id;
        var events = new List<string>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var title = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken titleToken = default;
        using var titles = new DrawerTitles((_, token, _) => { titleToken = token; return title.Task; },
            () => true, _ => events.Add("notice"), () => false);
        var commands = new DrawerCommands(
            (_, expected) => Task.FromResult(expectedPin = expected), (_, _) => Task.FromResult(true),
            _ => { events.Add("delete"); return finish.Task; },
            _ => submitting, () => selected, () => cleared = true,
            () => { events.Add("reload"); return Task.CompletedTask; }, _ => events.Add("notice"));
        await commands.ToggleAsync(Pin);
        Check(expectedPin && events.SequenceEqual(["reload"]), "Pin sends the expected prior state and reloads");
        events.Clear();
        bool blocked = false;
        try { await commands.DeleteAsync(Pin); }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked && events.Count == 0, "A submitting conversation cannot be deleted");
        submitting = false;
        Task Cover(Func<Task> apply) { events.Add("cover"); return apply(); }
        var deletion = commands.DeleteAndRefreshAsync(Pin, () => events.Add("dismiss"), Cover);
        selected = Ordinary.Id;
        finish.SetResult();
        await deletion.WaitAsync(Limit);
        Check(!cleared && events.SequenceEqual(["cover", "delete", "dismiss", "reload"]),
            "Deleting a selected chat refreshes the drawer without clearing a newer selection");
        events.Clear();
        await commands.DeleteAndRefreshAsync(Pin, () => events.Add("dismiss"), Cover);
        Check(events.SequenceEqual(["delete", "dismiss", "reload"]), "Background deletion refreshes after dismissal");
        events.Clear();
        var pending = titles.GenerateTitleAsync(Pin.Id, automatic: true);
        titles.Dispose();
        title.SetResult(true);
        await pending.WaitAsync(Limit);
        Check(titleToken.IsCancellationRequested && events.SequenceEqual(["notice"]),
            "Closing cancels automatic title work without publishing late success");
    }
}
