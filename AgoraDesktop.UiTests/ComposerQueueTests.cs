using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ComposerQueueTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task CheckQueueMotionAsync()
    {
        await using var response = await SendAsync();
        await response.PushAsync(new { content = "Working" });
        var host = Find<ComposerQueue>("QueueHost");
        var input = Find<TextBox>("DraftInput");
        await UntilAsync(() => string.IsNullOrEmpty(input.Text) && !input.IsReadOnly &&
            Find<Button>("SendButton").IsEffectivelyEnabled && host.Bounds.Height == 0, "active run can queue input");
        var samples = new List<(double Height, double Alpha, double Bottom, double Field)>();
        double FieldY() => input.TranslatePoint(default, window)!.Value.Y;
        void Observe(object? sender, EventArgs args)
        {
            var active = host.Current ?? host.Children.FirstOrDefault();
            if (active == null || active.Bounds.Height == 0) return;
            samples.Add((host.Bounds.Height, active.Opacity, active.Bounds.Bottom - host.Bounds.Height, FieldY()));
        }
        async Task Add(string text, int count)
        {
            input.Text = text;
            await UntilAsync(() => Find<Button>("SendButton").IsEffectivelyEnabled, "queue action enabled");
            Click("SendButton");
            var send = Find<Button>("SendButton");
            await UntilAsync(() => host.Current?.Children.Count == count && string.IsNullOrEmpty(input.Text) &&
                send.IsEffectivelyEnabled && AutomationProperties.GetName(send) == UiText.Get("Stop"),
                "queue admitted, cleared and ready to stop " + text);
        }
        void Remove(StackPanel panel, int index) => panel.Children[index].GetVisualDescendants()
            .OfType<Button>().Single(b => b.Name == "RemoveQueued").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool Settled(int count) => host.Children.Count == (count == 0 ? 0 : 1) && host.Bounds.Height == count * 44 &&
            (count == 0 || host.Current?.Opacity == 1);
        void CheckTravel(double min, double max, string description)
        {
            var travel = samples.Any(s => s.Height > min && s.Height < max && s.Alpha is > 0 and < 1);
            if (!travel)
                Console.WriteLine("Queue samples " + string.Join(", ", samples.Select(s => $"{s.Height:0.0}/{s.Alpha:0.00}").Distinct()));
            Check(travel, description + " has size and fade frames");
            Check(samples.All(s => Math.Abs(s.Bottom) <= 1.1), description + " stacks stay bottom aligned");
            Check(samples.Max(s => s.Field) - samples.Min(s => s.Field) < 2, description + " keeps the input anchored");
            samples.Clear();
        }

        // Opacity-only transitions (including reduced motion) need not cause a layout pass.
        bool recording = true;
        void Frame(TimeSpan elapsed)
        {
            if (!recording) return;
            Observe(null, EventArgs.Empty);
            window.RequestAnimationFrame(Frame);
        }
        window.RequestAnimationFrame(Frame);
        host.LayoutUpdated += Observe;
        try
        {
            await Add("First pending", 1);
            await UntilAsync(() => Settled(1), "queue expands to one row");
            CheckTravel(0, 44, "first enqueue");
            var first = host.Current!;
            Check(first.Children.Single().Bounds.Height == 40, "queue row is 40 plus the 4 gap");
            await Add("Second pending", 2);
            Check(!first.IsEnabled && !first.IsHitTestVisible &&
                AutomationProperties.GetAccessibilityView(first) == AccessibilityView.Raw, "outgoing queue is inert");
            await UntilAsync(() => Settled(2), "queue expands to two rows");
            CheckTravel(44, 88, "append");
            Remove(host.Current!, 0);
            await UntilAsync(() => Settled(1), "queue contracts after removal");
            CheckTravel(44, 88, "remove");
            Check(host.Current!.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Second pending"),
                "remove uses the current queue identity");
            // Interrupt an expansion while both old and new stacks are present.
            await Add("Transient", 2);
            await UntilAsync(() => host.Bounds.Height is > 44 and < 88, "queue expansion can be interrupted");
            Remove(host.Current!, 1);
            await UntilAsync(() => Settled(1), "rapid append and undo leaves one layer");
            Check(samples.All(s => s.Height >= 44 && s.Height < 88), "no jump to the cancelled height");
            samples.Clear();
            Remove(host.Current!, 0);
            await UntilAsync(() => Settled(0), "last queue layer released");
            CheckTravel(0, 44, "last removal");
            host.SetReducedMotion(true);
            await Add("Reduced", 1);
            await UntilAsync(() => Settled(1), "reduced queue insertion");
            Remove(host.Current!, 0);
            await UntilAsync(() => Settled(0), "reduced queue removal");
            Check(samples.All(s => s.Height is 0 or 44) && samples.Any(s => s.Alpha is > 0 and < 1),
                "reduced motion snaps only the height");
        }
        finally
        {
            recording = false;
            host.LayoutUpdated -= Observe;
            host.SetReducedMotion(false);
        }
        await response.FinishAsync("Done.");
        await UntilAsync(() => Lookup<Button>("RegenerateMessage")?.IsEffectivelyEnabled == true, "queue run settled");
    }
}
