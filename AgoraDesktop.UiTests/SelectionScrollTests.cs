using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class SelectionScrollTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    public static async Task CheckMarkdownEdgesAsync()
    {
        var view = new MarkdownView();
        var viewer = new ScrollViewer { Content = view, Name = "MessageScroll",
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var host = new Window { Content = viewer, Width = 410, Height = 250, ShowInTaskbar = false };
        host.Show();
        try
        {
            view.Update(string.Join(" ", Enumerable.Repeat("A single wrapped paragraph.", 150)));
            await view.RenderCompletion;
            await CheckDragSelectionAsync(host, viewer, view);
            view.Update("$$" + string.Join("+", Enumerable.Repeat("xyz", 50)) + "$$");
            await view.RenderCompletion;
            host.UpdateLayout();
            var math = view.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "MarkdownMathViewport");
            double end = math.Extent.Width - math.Viewport.Width;
            Check(end > 100, "formula overflows the viewport");
            void CheckMask(double x, int left, int right)
            {
                math.Offset = new Vector(x, 0);
                host.UpdateLayout();
                var mask = (LinearGradientBrush)((Control)math.Presenter!).OpacityMask!;
                var stops = mask.GradientStops;
                Check(Math.Abs(stops[0].Color.A - left) <= 1 && Math.Abs(stops[^1].Color.A - right) <= 1,
                    $"formula edge alphas at {x} are {left}, {right}");
            }
            CheckMask(0, 255, 0);
            CheckMask(20, 128, 0);
            CheckMask(end / 2, 0, 0);
            CheckMask(end - 20, 0, 128);
            CheckMask(end, 0, 255);
        }
        finally { host.Close(); }
    }

    internal void CheckComposerEdges()
    {
        var scroll = Find<ScrollViewer>("ComposerAttachmentScroll");
        var strip = (StackPanel)scroll.Content!;
        Check(strip.Children.Count == 0, "empty composer fixture");
        try
        {
            strip.Children.Add(new Border { Width = 1700, Height = 72 });
            scroll.IsVisible = true;
            window.UpdateLayout();
            var thumb = scroll.GetVisualDescendants().OfType<ScrollBar>()
                .Single(bar => bar.Orientation == Avalonia.Layout.Orientation.Horizontal)
                .GetVisualDescendants().OfType<Thumb>().Single();
            var pointer = new Pointer(88, PointerType.Mouse, true);
            var position = thumb.TranslatePoint(new Point(8, 6), window)!.Value;
            thumb.RaiseEvent(new PointerPressedEventArgs(thumb, pointer, window, position, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            window.UpdateLayout();
            var mask = (LinearGradientBrush)((Control)scroll.Presenter!).OpacityMask!;
            Check(mask.GradientStops[0].Color.A == 255 && mask.GradientStops[^1].Color.A == 0,
                "pressing the attachment thumb at the start leaves the left edge clear");
            thumb.RaiseEvent(new PointerReleasedEventArgs(thumb, pointer, window, position, 2,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None, MouseButton.Left));
            strip.Children.Clear();
            window.UpdateLayout();
            Check(((Control)scroll.Presenter!).OpacityMask == null, "attachment mask removed when content fits");
        }
        finally
        {
            strip.Children.Clear();
            scroll.IsVisible = false;
        }
    }

    internal static async Task CheckDragSelectionAsync(Window host, ScrollViewer viewer, MarkdownView view)
    {
        // Real pointer input activates the window. Synthetic events skip that OS step.
        if (!host.IsActive) host.Activate();
        await WaitFor(() => host.IsActive);
        Check(host.IsActive, $"{viewer.Name} receives drag input in an active window");
        viewer.Offset = default;
        host.UpdateLayout();
        var blocks = view.GetVisualDescendants().OfType<SearchableTextBlock>().ToList();
        var first = blocks.First();
        bool Selected() => blocks.Count == 1
            ? first.SelectedText.Length > 80
            : blocks.Count(b => b.SelectedText.Length > 0) > 1;
        var pointer = new Pointer(87, PointerType.Mouse, true);
        var start = first.TranslatePoint(new Point(4, 8), host)!.Value;
        first.RaiseEvent(new PointerPressedEventArgs(first, pointer, host, start, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
        Point Edge(double y) => viewer.TranslatePoint(new Point(54, y), host)!.Value;
        void Move(Point point) => first.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent,
            first, pointer, host, point, 2, new PointerPointProperties(RawInputModifiers.LeftMouseButton,
                PointerUpdateKind.Other), KeyModifiers.None));
        async Task WaitFor(Func<bool> condition)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && timer.ElapsedMilliseconds < 2000) await Task.Delay(15);
        }
        Move(Edge(viewer.Viewport.Height - 2));
        await WaitFor(() => viewer.Offset.Y > 100 && Selected());
        Console.WriteLine($"Selection {viewer.Name} active={host.IsActive} captured={pointer.Captured == first} " +
            $"offset={viewer.Offset.Y} selected={Selected()} blocks={blocks.Count}");
        Check(viewer.Offset.Y > 100 && Selected(),
            $"{viewer.Name} extends selection while the pointer stays at the bottom");
        Move(Edge(1));
        await WaitFor(() => viewer.Offset.Y < 20);
        Check(viewer.Offset.Y < 20, $"{viewer.Name} reverses at top");
        var end = Edge(viewer.Viewport.Height - 1);
        Move(end);
        await WaitFor(() => viewer.Offset.Y > 40);
        first.RaiseEvent(new PointerReleasedEventArgs(first, pointer, host, end, 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None, MouseButton.Left));
        double stopped = viewer.Offset.Y;
        await Task.Delay(100);
        Check(stopped > 40 && viewer.Offset.Y == stopped && Selected(),
            $"{viewer.Name} release stops scrolling and keeps selection");
        pointer.Capture(null);
    }
}
