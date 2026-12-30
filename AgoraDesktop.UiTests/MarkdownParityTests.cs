using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class MarkdownParityTests
{
    public static async Task CheckMarkdownParityAsync()
    {
        var (peak, reused, matches, reset) = await Task.Run(CheckGrowingMarkdown);
        Check(peak == 2 && reset == 1, "Only current Markdown blocks remain cached across appends and replacement");
        Check(reused && matches, "The stable prefix is reused and every streamed signature matches cold parsing");

        long born = Stopwatch.GetTimestamp();
        foreach (var (ms, expected) in new[] { (0, 0d), (125, .25), (250, .5), (500, 1d) })
            Check(Math.Abs(StreamingTextFade.Progress(born, born + Stopwatch.Frequency * ms / 1000) - expected) < .00001,
                $"Streaming fade advances at two per second at {ms}ms");

        var view = new MarkdownView();
        var host = new Window { Width = 410, Height = 320, Content = view, ShowInTaskbar = false };
        host.Show();
        try
        {
            async Task<SearchableTextBlock[]> Read(string source, bool streaming = false)
            {
                view.Update(source, streaming);
                await view.RenderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                host.UpdateLayout();
                var blocks = view.GetVisualDescendants().OfType<SearchableTextBlock>().ToArray();
                foreach (var block in blocks) block.SelectAll();
                return blocks;
            }

            const string inline = @"start \(a^2\) and \(b\) text";
            var math = await Read(inline + "\n\n$$x+y$$\n\nlast");
            Check(math.Length == 3 && math[0].SelectedSourceText() == inline, "Inline formula copy retains original delimiters");
            foreach (var (start, end) in new[] { (0, 2), (2, 0) })
                Check(MarkdownSelection.SelectedSource(math, start, end) == inline + "\n$$x+y$$\nlast",
                    "Forward and reverse cross-block selection restore display and inline math");
            math[0].SelectionStart = 6;
            math[0].SelectionEnd = 7;
            Check(math[0].SelectedSourceText() == @"\(a^2\)", "Copy just one embedded formula");

            const string prefix = "stable\n\nsee [Agora][My  Link]\n\n";
            const string doc = prefix + "[my link]: https://example.org/\n";
            var before = await Read(prefix, true);
            var linked = await Read(doc, true);
            Check(ReferenceEquals(before[0], linked[0]) && linked.Length == 2 &&
                linked[1].SelectedSourceText() == "see Agora", "Late references update only dependent blocks");
            var settled = await Read(doc);
            Check(ReferenceEquals(linked[1], settled[1]), "Settlement retains the resolved paragraph");
            var nested = await Read("see [Agora][x]\n\n> [x]: https://example.org/\n\n- [y]: https://example.org/");
            Check(nested.Length == 1 && nested[0].SelectedSourceText() == "see Agora" && view.Children.Count == 1,
                "Definitions in quotes and lists do not leave empty rows");
            Check((await Read(prefix))[1].SelectedSourceText() != "see Agora", "Reset discards old link definitions");

            var wide = "$$" + string.Join("+", Enumerable.Repeat("xyz", 60)) + "$$";
            await Read(wide, true);
            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "MarkdownMathViewport");
            scroll.Offset = new Vector(60, 0);
            host.UpdateLayout();
            int renders = 0;
            view.Rendered += () => renders++;
            view.Update(wide + "\n\nfirst", true);
            await Task.Delay(20);
            Check(renders == 0 && scroll.Offset.X == 60, "Horizontal scrolling keeps the live tree in place");
            var last = await Read(wide + "\n\nlatest");
            Check(renders == 1 && last[^1].SelectedSourceText() == "latest" && scroll.IsLoaded && scroll.Offset.X == 60,
                "Only the newest snapshot publishes after horizontal scrolling");

            view.Update(wide + "\n\nlatest", true);
            scroll.Offset = new Vector(90, 0);
            host.UpdateLayout();
            Check(view.HorizontalGestures.Active, "The streaming viewport has an active horizontal gesture");
            view.Update(wide + "\n\nqueued", true);
            host.Content = null;
            Check(!view.HorizontalGestures.Active, "Detaching releases the gesture without waiting for idle");
            await view.RenderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            host.Content = view;
            var resumed = await Read(wide + "\n\nqueued");
            Check(resumed[^1].SelectedSourceText() == "queued" && resumed[^1].IsHitTestVisible,
                "Detached publication completes and settlement restores text selection");

            const string partial = "Answer ([pending";
            string ordinary = (await Read(partial)).Single().SelectedSourceText();
            view.SetCitations([], 0, _ => { }, withholdWrapper: true);
            Check((await Read(partial, true)).Single().SelectedSourceText().Trim() == "Answer",
                "a streaming citation may withhold an unfinished wrapper");
            string restored = (await Read(partial)).Single().SelectedSourceText();
            Check(restored == ordinary && restored.EndsWith("pending", StringComparison.Ordinal),
                "settling unchanged source renders the same suffix as a non-streaming answer");
            view.SetCitations([], 0, _ => { });
            view.Update(string.Concat(Enumerable.Repeat("long paragraph text\n\n", 1500)), true);
            host.Content = null;
            view.Update("replacement on another branch", true);
            await view.RenderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            host.Content = view;
            Check((await Read("replacement on another branch")).Single().SelectedSourceText() ==
                "replacement on another branch", "detached parsing cannot overwrite a replacement after reattachment");
        }
        finally { host.Close(); }
    }

    private static (int Peak, bool Reused, bool Matches, int Reset) CheckGrowingMarkdown()
    {
        var parser = new MarkdownDocumentParser();
        int peak = 0;
        string? prefix = null;
        bool reused = true, matches = true;
        for (int length = 1; length <= 256; ++length)
        {
            var source = "fixed\n\n" + new string('a', length);
            var snapshot = parser.Parse(source, false, true, 0);
            var cold = new MarkdownDocumentParser().Parse(source, false, true, 0);
            peak = Math.Max(peak, parser.CachedBlockCount);
            prefix ??= snapshot.Blocks[0].Signature;
            reused &= ReferenceEquals(snapshot.Blocks[0].Signature, prefix);
            matches &= snapshot.Blocks.Select(b => b.Signature).SequenceEqual(cold.Blocks.Select(b => b.Signature));
        }
        parser.Parse("fixed\n\n~~~cs\nopen", false, true, 0);
        return (peak, reused, matches, parser.CachedBlockCount);
    }
}
