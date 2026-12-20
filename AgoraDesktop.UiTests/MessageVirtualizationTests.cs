using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    // A pagination window containing one user turn still needs bounded visuals.
    public static async Task CheckMessageVirtualizationAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-WindowTest-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            var paths = new DesktopDataPaths(directory.FullName);
            await using var runtime = new DesktopRuntime(paths, client);
            runtime.SetProviderKey("OpenAI", "test-only-fake-key");
            runtime.SetFetchedModels("OpenAI", [Model]);
            runtime.SetEnabledModels([new("OpenAI", Model)]);
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = "en";
                root["titleGenerationEnabled"] = false;
                root["activeProvider"] = "OpenAI";
                root["activeModel"] = Model;
                root["desktopAutoUpdateCheck"] = false;
            });
            SeedLongTurn(paths);
            var window = new MainWindow(runtime) { Width = 1280, Height = 800 };
            desktop.MainWindow = window;
            window.Show();
            try { await new WindowTests(window, provider).CheckLongTurnAsync(); }
            finally { window.Close(); }
            Check(provider.Requests == 1, "Only explicit regeneration started a request");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void SeedLongTurn(DesktopDataPaths paths)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload)
            VALUES('long','Long turn',2,2,0,'{}');
            INSERT INTO runs VALUES('turn','long',NULL,2,0,1,2,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('r0','long',NULL,'turn',0,NULL,0,4,1,NULL,'{"text":"Beginning"}');
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO messages VALUES('r'||$n,'long','r'||($n-1),'turn',$n,NULL,1,4,$n+1,$model,$payload);
            """;
        cmd.Parameters.AddWithValue("$model", Model);
        var number = cmd.Parameters.Add("$n", SqliteType.Integer);
        var payload = cmd.Parameters.Add("$payload", SqliteType.Text);
        for (int n = 1; n <= 300; n++)
        {
            number.Value = n;
            string text = n switch
            {
                4 => "$$" + string.Join("+", Enumerable.Repeat("abc", 48)) + "$$",
                120 => "UniqueSearchPosition",
                _ => $"Message {n}: " + string.Concat(Enumerable.Repeat("variable height ", n % 19 + 1))
            };
            payload.Value = n == 120
                ? JsonSerializer.Serialize(new { text = "UniqueSearchPosition", segments = new[] {
                    new { type = "text", content = "**Excluded** Phone Use\n\nThe final Markdown report is " + text } } })
                : JsonSerializer.Serialize(new { text, segments = new[] { new { type = "text", content = text } } });
            cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private async Task CheckLongTurnAsync()
    {
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "long");
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "long conversation listed");
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var scroll = Find<ScrollViewer>("MessageScroll");
        var column = (StackPanel)scroll.Content!;
        IEnumerable<WebMessageEntrance> Rows() => column.Children.OfType<WebMessageEntrance>();
        WebMessageEntrance? Row(string id) => Rows().FirstOrDefault(r => (string?)r.Tag == id);
        bool Visible(string id) => Row(id) is { } row && row.TranslatePoint(default, scroll) is { } p &&
            p.Y + row.Bounds.Height > 60 && p.Y < scroll.Viewport.Height - 160;
        bool Bottom() => scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y < 2;
        await UntilAsync(() => scroll.IsEffectivelyEnabled && scroll.Offset.Y > 10000 && Bottom() &&
            Row("r300")?.Bounds.Height > 0, "long turn opens at the tail");
        await Task.Delay(120);
        Console.WriteLine($"Long turn realized {Rows().Count()}/301 rows with {column.Children.Count} column children");
        Check(Rows().Count() < 60 && Row("r120") is null && column.Children.Count < 70,
            "a long turn keeps only viewport controls and gap spacers");
        WeakReference[] observed = Rows().Where(r => r.Tag is not ("r0" or "r300")).Select(r => new WeakReference(r)).ToArray();
        scroll.Offset = default;
        await UntilAsync(() => Visible("r1") && Lookup<ScrollViewer>("MarkdownMathViewport")?.Extent.Width > 1000,
            "jump to first row realizes the formula");
        var selection = Row("r3")!.GetVisualDescendants().OfType<WebSearchText>().First();
        selection.SelectAll();
        Find<ScrollViewer>("MarkdownMathViewport").Offset = new Vector(220, 0);
        window.UpdateLayout();
        scroll.Offset = new Vector(0, scroll.Extent.Height * .65);
        await UntilAsync(() => Row("r4") == null && Rows().Any(r => r.Bounds.Contains(
            new Point(20, scroll.Offset.Y + 200))), "jump into estimated region replaces old controls");
        await Task.Delay(160);
        Check(selection.IsAttachedToVisualTree() && selection.SelectedText.Contains("Message 3:"),
            "selected text stays attached outside the viewport");
        selection.SelectionEnd = selection.SelectionStart;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Console.WriteLine($"Long turn released {observed.Count(r => !r.IsAlive)}/{observed.Length} sampled visual trees");
        Check(observed.Length > 2 && observed.Count(r => r.IsAlive) < observed.Length / 2,
            "detached tail visual trees are collectible");
        scroll.Offset = default;
        await UntilAsync(() => Lookup<ScrollViewer>("MarkdownMathViewport")?.Offset.X > 210,
            "returning to a recycled formula restores horizontal offset");

        Click("MoreButton");
        ClickMenuItem(await MenuAsync("open long conversation menu"), "ThreadSearchMenu");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") != null, "thread search appears");
        Find<TextBox>("ThreadSearchField").Text = "UniqueSearchPosition";
        await UntilAsync(() => Visible("r120") && Row("r120")?.TranslatePoint(default, scroll)?.Y is > 225 and < 420 &&
            Find<TextBlock>("ThreadSearchCount").Text == "1/1",
            "search jumps to a previously unrealized row");
        var highlighted = Row("r120")!.GetVisualDescendants().OfType<WebSearchText>()
            .SelectMany(t => t.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? [])
            .Where(run => run.Background is Avalonia.Media.ISolidColorBrush ink && ink.Color.R == 255)
            .Select(run => run.Text);
        Check(string.Concat(highlighted) == "UniqueSearchPosition", "highlight matches rendered answer despite stale payload text");
        Click("ThreadSearchBack");
        await UntilAsync(() => Lookup<TextBox>("ThreadSearchField") == null, "leave thread search");
        window.Width = 540;
        await Task.Delay(200);
        Check(Rows().Count() < 65 && Visible("r120"), "resize preserves the reading anchor");
        scroll.ScrollToEnd();
        await UntilAsync(() => Row("r299")?.Bounds.Height > 0 && Bottom(), "tail can be reached after reflow");
        Check(provider.Requests == 0, "Virtualizing history does not start requests");
        await UntilAsync(() => Lookup<Button>("RegenerateMessage") is { IsEffectivelyEnabled: true }, "regenerate enabled");
        Click("RegenerateMessage");
        await using var response = await provider.NextAsync().WaitAsync(Limit);
        await response.PushAsync(new { content = "Regenerated response\n\n" });
        await UntilAsync(() => Row("r300") == null, "old branch retires");
        await response.PushAsync(new { content = string.Join("\n\n", Enumerable.Repeat("A long new reply.", 46)) });
        await UntilAsync(() => scroll.Extent.Height > 1500 && Bottom(), "regeneration follows new content");
        await response.FinishAsync("Settled.");
        await UntilAsync(() => Lookup<Button>("PreviousBranch") is { IsEffectivelyEnabled: true }, "previous branch enabled");
        Click("PreviousBranch");
        await UntilAsync(() => scroll.IsEffectivelyEnabled && Visible("r0") && Visible("r1") &&
            Row("r300") != null && Row("r120") == null, "return to the long branch positions its user anchor");
    }
}
