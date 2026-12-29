using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    public static async Task CheckMarkdownParityAsync()
    {
        long born = Stopwatch.GetTimestamp();
        foreach (var (ms, expected) in new[] { (0, 0d), (125, .25), (250, .5), (500, 1d) })
            Check(Math.Abs(StreamingTextFade.Progress(born, born + Stopwatch.Frequency * ms / 1000) - expected) < .00001,
                $"Streaming fade advances at two per second at {ms}ms");

        var view = new MarkdownView();
        var host = new Window { Width = 410, Height = 320, Content = view, ShowInTaskbar = false };
        host.Show();
        try
        {
            async Task<WebSearchText[]> Read(string source, bool streaming = false)
            {
                view.Update(source, streaming);
                await view.RenderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                host.UpdateLayout();
                var blocks = view.GetVisualDescendants().OfType<WebSearchText>().ToArray();
                foreach (var block in blocks) block.SelectAll();
                return blocks;
            }

            const string inline = @"start \(a^2\) and \(b\) text";
            var math = await Read(inline + "\n\n$$x+y$$\n\nlast");
            Check(math.Length == 3 && math[0].SelectedSourceText() == inline, "Inline formula copy retains original delimiters");
            foreach (var (start, end) in new[] { (0, 2), (2, 0) })
                Check(MarkdownView.SelectedSource(math, start, end) == inline + "\n$$x+y$$\nlast",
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
}
