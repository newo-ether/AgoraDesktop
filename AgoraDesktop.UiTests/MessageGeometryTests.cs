using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class MessageGeometryTests(MainWindow host, FakeProvider fake) : WindowFixture(host, fake)
{
    internal static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var directory = Directory.CreateTempSubdirectory("AgoraDesktop-Geometry-");
        try
        {
            using var fake = new FakeProvider();
            using var client = new HttpClient(fake);
            var paths = new DesktopDataPaths(directory.FullName);
            await using var runtime = new DesktopRuntime(paths, client);
            runtime.Settings.Update(root =>
            {
                root["appLanguage"] = "en";
                root["desktopAutoUpdateCheck"] = false;
                root["titleGenerationEnabled"] = false;
            });
            Seed(paths);
            var host = new MainWindow(runtime)
            {
                Width = 1360, Height = 760, ShowInTaskbar = false, ShowActivated = false,
                Position = new PixelPoint(-18000, -18000)
            };
            desktop.MainWindow = host;
            host.Show();
            try { await new MessageGeometryTests(host, fake).ExerciseAsync(); }
            finally { host.Close(); }
        }
        finally { directory.Delete(true); }
    }

    private static void Seed(DesktopDataPaths paths)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.Database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversations(id,title,last_updated,data_changed_at,unread,payload) VALUES('geometry','Geometry',2,2,0,'{}');
            INSERT INTO runs VALUES('run','geometry',NULL,2,0,1,2,NULL,2,0,NULL,'{}');
            INSERT INTO messages VALUES('question','geometry',NULL,'run',0,NULL,0,4,1,NULL,'{"text":"Question"}');
            INSERT INTO messages VALUES('answer','geometry','question','run',1,NULL,1,4,2,$model,$payload);
            """;
        string text = string.Join("\n\n", Enumerable.Range(1, 96).Select(i =>
            $"**Section {i}** " + string.Concat(Enumerable.Repeat("A Markdown paragraph with `code` and words to wrap. ", 6))));
        cmd.Parameters.AddWithValue("$model", Model);
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new { text, segments = new[] { new { type = "text", content = text } } }));
        cmd.ExecuteNonQuery();
    }

    private async Task ExerciseAsync()
    {
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "ConversationRow" && b.Tag is "geometry");
        await UntilAsync(() => Entry()?.IsEffectivelyVisible == true, "geometry history available");
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var scroll = Find<ScrollViewer>("MessageScroll");
        var column = (StackPanel)scroll.Content!;
        MarkdownView? Body() => column.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
        await UntilAsync(() => scroll.IsEffectivelyEnabled && Body()?.Bounds.Height > 2000 && scroll.Offset.Y > 1000, "long answer ready");
        var view = Body()!;
        await view.RenderCompletion;
        await Task.Delay(500);
        var texts = view.GetVisualDescendants().OfType<SearchableTextBlock>().ToArray();
        Check(texts.Length >= 96, "real formatted paragraphs mounted");
        texts[10].SelectAll();
        var selected = texts[10].SelectedText;
        int publications = 0, masks = 0, widths = 0, layouts = 0, changes = 0;
        view.Rendered += () => publications++;
        view.SizeChanged += (_, args) => { if (args.WidthChanged) widths++; };
        scroll.PropertyChanged += (_, args) => { if (args.Property == Visual.OpacityMaskProperty) masks++; };
        var sample = texts[texts.Length / 2];
        var chat = Find<Grid>("Chat");
        var drawer = Find<Border>("Drawer");
        var composer = Find<ChatComposer>("ComposerHost");
        var prior = sample.TextLayout;
        var failures = new List<string>();
        void Expect(bool passed, string label) { if (!passed) failures.Add(label); }
        void Observe(object? sender, EventArgs args)
        {
            layouts++;
            if (ReferenceEquals(prior, sample.TextLayout)) return;
            prior = sample.TextLayout;
            changes++;
        }
        double BottomGap() => scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
        async Task Probe(string name, Action act)
        {
            masks = widths = layouts = changes = 0;
            var before = texts.Select(t => t.TextLayout).ToArray();
            var start = view.Bounds.Width;
            double initialBottom = column.Margin.Bottom;
            prior = sample.TextLayout;
            var anchor = texts.LastOrDefault(t => t.TranslatePoint(default, scroll)?.Y <= scroll.Viewport.Height * .4);
            var y = anchor?.TranslatePoint(default, scroll)?.Y;
            bool atEnd = BottomGap() <= 1;
            window.LayoutUpdated += Observe;
            try { act(); await Task.Delay(580); window.UpdateLayout(); }
            finally { window.LayoutUpdated -= Observe; }
            int changed = texts.Where((t, i) => !ReferenceEquals(before[i], t.TextLayout)).Count();
            Console.WriteLine($"GEOMETRY {name}: width={start:F1}->{view.Bounds.Width:F1} widths={widths} layouts={layouts} sample={changes} paragraphs={changed}/{texts.Length} masks={masks} margin={column.Margin.Bottom:F1} offset={scroll.Offset.Y:F1} gap={BottomGap():F1} lines={sample.TextLayout.TextLines.Count}");
            Check(publications == 0 && Body() == view && sample.IsAttachedToVisualTree(), name + " retains Markdown");
            if (atEnd) Expect(BottomGap() <= 1, name + " retains end");
            else if (anchor != null && y.HasValue)
            {
                double drift = anchor.TranslatePoint(default, scroll)!.Value.Y - y.Value;
                Console.WriteLine($"ANCHOR {name}: drift={drift:F1}");
                Expect(Math.Abs(drift) <= 1, name + " retains the middle paragraph");
            }
            if (start == view.Bounds.Width) Expect(changed == 0 && changes == 0, name + " retains text layouts");
            else Expect(widths == 1 && changes == 1, name + " reflows only once");
            if (initialBottom == column.Margin.Bottom) Expect(masks == 0, name + " retains the mask");
            else Expect(masks > 0 && Math.Abs(column.Margin.Bottom - composer.Bounds.Height - 8) < 1 &&
                scroll.OpacityMask is LinearGradientBrush brush &&
                Math.Abs(brush.GradientStops[1].Offset - (1 - composer.Bounds.Height / scroll.Bounds.Height)) < .001,
                name + " updates the actual mask and bottom clearance");
        }
        scroll.Offset = new Vector(0, Math.Round(scroll.Extent.Height * .45));
        await Task.Delay(160);
        double offset = scroll.Offset.Y;
        await Probe("wide-close", () => Click("DrawerToggle"));
        await Probe("wide-open", () => Click("DrawerToggle"));
        var input = Find<TextBox>("DraftInput");
        double collapsed = column.Margin.Bottom;
        await Probe("grow", () => input.Text = "one\ntwo\nthree\nfour\nfive");
        Check(column.Margin.Bottom > collapsed + 40, "multiline input increases the inset");
        await Probe("shrink", () => input.Text = "");
        Check(Math.Abs(offset - scroll.Offset.Y) <= 1, "middle reader keeps its offset");
        window.Width = 800;
        await Task.Delay(550);
        await Probe("modal-open", () => Click("DrawerToggle"));
        await Probe("modal-close", () => Click("DrawerToggle"));
        window.Width = 1060;
        await Task.Delay(550);
        var narrowWidth = view.Bounds.Width;
        int narrowLines = sample.TextLayout.TextLines.Count;
        await Probe("reflow-close", () => Click("DrawerToggle"));
        Check(Math.Abs(column.Bounds.Width - 824) <= 1 && sample.TextLayout.TextLines.Count < narrowLines,
            "closing restores the capped column and wider wrapping");
        await Probe("reflow-open", () => Click("DrawerToggle"));
        Check(Math.Abs(view.Bounds.Width - narrowWidth) <= 1 && sample.TextLayout.TextLines.Count == narrowLines &&
            Math.Abs(column.Bounds.Width - (scroll.Viewport.Width - MessageRail.Inset - 8)) <= 1,
            "open drawer leaves the rail clear and restores narrow wrapping");
        Click("DrawerToggle");
        await UntilAsync(() => chat.Margin.Left > 0 && chat.Margin.Left < drawer.Width, "wide drawer is moving");
        Click("DrawerToggle");
        await UntilAsync(() => chat.Margin.Left == drawer.Width && double.IsNaN(column.Width), "reversal releases transient width");
        Check(Math.Abs(view.Bounds.Width - narrowWidth) <= 1, "reversal restores the available width");
        scroll.ScrollToEnd();
        await Task.Delay(180);
        Check(BottomGap() <= 1, "explicit jump reached end");
        await Probe("end-grow", () => input.Text = "one\ntwo\nthree\nfour\nfive");
        await Probe("end-shrink", () => input.Text = "");
        await Probe("end-close", () => Click("DrawerToggle"));
        await Probe("end-open", () => Click("DrawerToggle"));
        scroll.Offset = new Vector(0, scroll.Offset.Y - 480);
        await Task.Delay(160);
        await Probe("detached-grow", () => input.Text = "one\ntwo\nthree\nfour\nfive");
        Check(BottomGap() > 480, "upward input releases the retained end");
        // Near the cap, the left gutter changes too. Reversing the animation or
        // removing transitions must not leave a fixed width on subsequent resizes.
        input.Text = "";
        window.Width = 1220;
        await Task.Delay(550);
        scroll.Offset = new Vector(0, Math.Round(scroll.Extent.Height * .45));
        await Task.Delay(160);
        await Probe("gutter-close", () => Click("DrawerToggle"));
        await Probe("gutter-open", () => Click("DrawerToggle"));
        chat.Transitions = drawer.Transitions = null;
        await Probe("snap-close", () => Click("DrawerToggle"));
        await Probe("snap-open", () => Click("DrawerToggle"));
        Check(double.IsNaN(column.Width) && Math.Abs(column.Bounds.Width - 802) <= 1,
            "direct drawer changes restore normal sizing near the width cap");
        Check(provider.Requests == 0, "geometry changes never contact a provider");
        Check(!string.IsNullOrEmpty(selected) && texts[10].SelectedText == selected, "formatted selection survives reflow");
        Check(failures.Count == 0, failures.Count == 0 ? "stable layouts and anchor positions" : string.Join("; ", failures));
    }
}
