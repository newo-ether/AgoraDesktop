using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal static class MarkdownLongTraceTests
{
    private const int Count = 400;
    private const string Intro = @"中英对照 Numerical analysis 计算过程 \(x^2+y^2\) and **\(a+b\)**. ";
    private const string Explanation = "We evaluate the sequence term by term, 每一步计算都应保持原有排版和公式。";
    private const string Tail = "末尾 [文档][ref]\n\n~~~tex\n$$code$$\n~~~\n\n";

    private static string Sample()
    {
        var builder = new StringBuilder();
        for (int i = 0; i < Count; i++)
            builder.Append(Intro).Append(Explanation).Append(Explanation).Append(Explanation).Append(Explanation)
                .Append("\n\n$$\\frac{x_").Append(i).Append("+1}{1+y}$$\n\n");
        return builder.Append(Tail).ToString();
    }

    internal static async Task RunAsync()
    {
        var view = new MarkdownView();
        var host = new Window
        {
            Width = 760, Height = 420, ShowInTaskbar = false, ShowActivated = false,
            Position = new PixelPoint(-18000, -18000), Content = new ScrollViewer { Content = view }
        };
        host.Show();
        try
        {
            await ShowAsync(host, view, @"warm-up \(x\) $$\frac{a}{b}$$", false);
            var sample = Sample();
            Check(sample.Length > 100000, "Long trace uses more than 100,000 characters");
            await MeasureAsync("initial", () => ShowAsync(host, view, sample, true));
            var first = view.Children[0];
            await MeasureAsync("append", async () =>
            {
                for (int i = 0; i < 4; i++)
                    await ShowAsync(host, view, sample + "追加 " + new string('a', i + 1), true);
            });
            Check(ReferenceEquals(first, view.Children[0]), "Streaming reuses the first mixed formula paragraph");
            string settled = sample + "追加 aaaa\n\n[ref]: https://example.org/\n";
            await MeasureAsync("settle", () => ShowAsync(host, view, settled, false));
            var all = view.GetVisualDescendants().ToArray();
            var formulas = all.OfType<DesktopFormula>().ToArray();
            Console.WriteLine($"TRACE length={settled.Length} visuals={all.Length} formulas={formulas.Length}");
            Check(formulas.Count(f => f.Display) == Count && formulas.Count(f => !f.Display) == Count * 2,
                "Display and inline formulas survive streaming and code stays literal");
            var texts = all.OfType<SearchableTextBlock>().ToArray();
            Check(texts.All(t => t.IsHitTestVisible), "Settlement restores text hit testing");
            Check(Copy(texts[0]).StartsWith(Intro.Replace("**", ""), StringComparison.Ordinal) &&
                Copy(texts[1]) == @"$$\frac{x_0+1}{1+y}$$", "Long mixed-language copy preserves formula source");
            Check(texts.Any(t => Copy(t) == "末尾 文档"), "Late references resolve in the settled message");
            view.Update(sample + "branch", true);
            await ShowAsync(host, view, "最新消息", false);
            Check(view.Children.Count == 1 && Copy((SearchableTextBlock)view.Children[0]) == "最新消息",
                "A replacement supersedes an in-flight long trace");
            await CheckBurstAsync(host, view, sample[..32000]);
            await CheckSectionsAsync(host, view, sample[..^Tail.Length].Replace("\n\n", "\n"));
            await CheckResizeAsync(host, view);
        }
        finally { host.Close(); }
    }

    private static async Task CheckBurstAsync(Window host, MarkdownView view, string prefix)
    {
        Control? firstBatch = null;
        int completed = 0;
        void Capture(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
        {
            if (firstBatch != null || view.Children.Count < 16) return;
            firstBatch = view.Children[0];
            Avalonia.Threading.Dispatcher.UIThread.Post(() => view.Update(prefix + "补充", true));
        }
        void Completed() => completed++;
        view.Children.CollectionChanged += Capture;
        view.Rendered += Completed;
        try
        {
            await MeasureAsync("burst", () => ShowAsync(host, view, prefix, true));
            Check(firstBatch != null && ReferenceEquals(firstBatch, view.Children[0]) && completed == 1 &&
                view.Source.EndsWith("补充", StringComparison.Ordinal),
                "An append during publication retains mounted paragraphs and completes only the latest revision");
        }
        finally
        {
            view.Children.CollectionChanged -= Capture;
            view.Rendered -= Completed;
        }
    }

    private static async Task CheckSectionsAsync(Window host, MarkdownView view, string paragraph)
    {
        await MeasureAsync("single-paragraph", () => ShowAsync(host, view, paragraph, true));
        Check(view.Children.Count > 1, "One long paragraph can yield between display equations");
        var first = view.Children[0];
        await MeasureAsync("single-paragraph-append", () => ShowAsync(host, view, paragraph + "追加", true));
        Check(ReferenceEquals(view.Children[0], first), "A growing paragraph retains earlier display groups");
        await ShowAsync(host, view, paragraph + "追加", false);
        var texts = view.GetVisualDescendants().OfType<SearchableTextBlock>().ToArray();
        Check(texts.Length == Count * 2 + 1 && Copy(texts[^1]) == "追加",
            "Sections add no new rows or line breaks");
        var copied = string.Join("\n", texts.Select(Copy));
        Check(copied == paragraph.Replace("**", "") + "追加",
            "All section boundaries preserve prose, nested emphasis, inline and display TeX in order");
        Check(texts[16].SourcePositions[0] == paragraph.IndexOf(Intro, paragraph.IndexOf("x_7+", StringComparison.Ordinal),
            StringComparison.Ordinal), "Source positions stay absolute across a section boundary");
    }

    private static async Task CheckResizeAsync(Window host, MarkdownView view)
    {
        var math = string.Join("+", Enumerable.Repeat("xyz", 6));
        string inline = "行内 \\(" + math + "\\)";
        string display = "$$" + math + "$$";
        await ShowAsync(host, view, inline + "\n\n" + display, false);
        var original = view.GetVisualDescendants().OfType<DesktopFormula>().ToArray();
        Check(original.Length == 2 && !view.GetVisualDescendants().OfType<ScrollViewer>().Any(),
            "Fitting equations do not mount a scrollbar template");
        view.Width = 180;
        host.UpdateLayout();
        host.UpdateLayout();
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().ToArray();
        Check(scroll.Length == 2 && scroll.All(v => v.Extent.Width > v.Viewport.Width),
            "Inline and display TeX become scrollable on narrow resize");
        view.Width = double.NaN;
        host.UpdateLayout();
        var texts = view.GetVisualDescendants().OfType<SearchableTextBlock>().ToArray();
        Check(view.GetVisualDescendants().OfType<DesktopFormula>().SequenceEqual(original) &&
            Copy(texts[0]) == inline && Copy(texts[1]) == display, "Resizing preserves formula identity and source copy");
    }

    private static string Copy(SearchableTextBlock text)
    {
        text.SelectAll();
        return text.SelectedSourceText();
    }

    private static async Task ShowAsync(Window host, MarkdownView view, string value, bool streaming)
    {
        view.Update(value, streaming);
        await view.RenderCompletion.WaitAsync(TimeSpan.FromSeconds(90));
        host.UpdateLayout();
    }

    private static async Task MeasureAsync(string name, Func<Task> operation)
    {
        long before = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        await operation();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"TRACE {name} ms={elapsed:F1} managed={(GC.GetTotalAllocatedBytes(true) - before) / 1024.0 / 1024:F1}MiB");
    }
}
