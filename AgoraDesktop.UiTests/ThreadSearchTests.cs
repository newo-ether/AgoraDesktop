using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ThreadSearchTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task SearchBeforeSwitchAsync()
    {
        Click("MoreButton");
        ClickMenuItem(await MenuAsync("open the parent conversation menu"), "ThreadSearchMenu");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") != null, "parent search appears");
        Find<TextBox>("ThreadSearchField").Text = "PARENT QUESTION";
        await UntilAsync(() => Find<TextBlock>("ThreadSearchCount").Text == "1/1", "parent user text is searchable");
    }

    internal async Task CheckThreadSearchAsync(DesktopRuntime runtime)
    {
        var field = new SearchableTextBlock { Text = "Cat and dog" };
        field.PaintSearch([new("test", 0, 3)], "test:0:3");
        field.PaintSearch([], null);
        Check(field.Text == "Cat and dog", "Leaving search restores plain text without case changes");
        field.SelectionStart = 4;
        field.SelectionEnd = 7;
        field.PaintSearch([], null);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) field.PaintSearch([], null, i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"Idle search paint 1000 calls allocated {allocated} bytes");
        Check(allocated == 0 && field.SelectedText == "and", "Unmatched text keeps selection without rebuilding paint keys");

        static StoredMessage Answer(string id, string body, string chat = "A") =>
            new(id, chat, null, "run", 0, StoredMessageRole.Model, StoredMessageStatus.Success, 1,
                payload: new JsonObjectPayload(JsonSerializer.Serialize(new
                {
                    text = "unchanged",
                    segments = new[] { new { type = "answer", content = body } }
                })));

        var first = Answer("same", "Cat βCAT [cat](https://cat.example) ![cat](cat.png)");
        var last = Answer("last", "catcat");
        var rows = new[] { first, Answer("gap", "no match"), last };
        var before = ThreadSearchResults.Build(rows, "cAt", null, CancellationToken.None);
        Check(before.Matches.Select(m => m.Key).SequenceEqual(
            ["same:0:3", "same:5:8", "same:10:13", "last:0:3", "last:3:6"]),
            "Ordinal case-insensitive offsets skip image syntax and the link destination");
        Check(before.FirstIndex("last") == 3 && before.NearestRow("gap") == 0,
            "Nearest unloaded match breaks equal-distance ties in path order");
        var edited = Answer("same", "new CAT");
        var after = ThreadSearchResults.Build([edited, rows[1], last], "cAt", before, CancellationToken.None);
        Check(!ThreadSearchResults.SameRows([first], [edited]) &&
            after.ForRow("same").Single() == new TextSearchMatch("same", 4, 7) &&
            ReferenceEquals(before.ForRow("last"), after.ForRow("last")) && after.FirstIndex("last") == 1,
            "An edited answer under the same ID invalidates only that row and renumbers later matches");
        var other = Answer("same", "new CAT", "B");
        Check(!ThreadSearchResults.SameRows([edited], [other]) &&
            !ReferenceEquals(after.ForRow("same"),
                ThreadSearchResults.Build([other], "cAt", after, CancellationToken.None).ForRow("same")),
            "Equal row IDs and payloads in separate conversations cannot share the result");
        Check(ThreadSearchResults.Build([first], "catcat", before, CancellationToken.None).Matches.Count == 0,
            "Changing the query cannot reuse old highlights");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool stopped = false;
        try { ThreadSearchResults.Build(rows, "cat", before, cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "A cancelled worker stops before decoding history");

        var path = new ChatPath(runtime.Store.ReadSnapshot("long")!);
        var parent = new ChatPath(runtime.Store.ReadSnapshot("parent")!);
        ThreadSearchSession? visit = null;
        int computed = 0, resets = 0;
        var published = new List<string>();
        using var session = new ThreadSearchSession(path, results =>
        {
            // Change the query after the worker has finished but before the UI publishes the old cursor.
            if (++computed == 1) visit!.Bar.Field.Text = "UniqueSearchPosition";
            return 0;
        });
        visit = session;
        session.Dismissed += session.Dispose;
        session.SelectionChanged += (match, _) =>
        {
            if (match != null) published.Add(match.MessageId);
            else resets++;
        };
        session.Bar.Field.Text = "variable";
        session.Refresh(new ChatPath(path.Graph));
        await UntilAsync(() => session.Active?.MessageId == "r120", "new query wins during publication");
        Check(computed == 2 && resets == 2 && published.SequenceEqual(["r120"]),
            "An equivalent reload never restarts the worker and the old cursor is never published");
        session.Bar.Field.Text = "  ";
        Check(session.Active == null && session.Matches("r120").Count == 0 && !session.Filtering,
            "Clearing search removes its current match immediately");
        session.Bar.Field.Text = "Message";
        session.Refresh(parent);
        int retired = resets;
        session.Bar.Field.Text = "Beginning";
        session.Bar.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(session.Active == null && resets == retired, "A conversation change disconnects the toolbar");
    }
}
