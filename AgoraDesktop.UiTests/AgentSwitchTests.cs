using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class AgentSwitchTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task CheckAgentSwitchesAsync(bool narrow)
    {
        if (narrow) Click("DrawerToggle");
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "parent");
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "parent conversation listed");
        var cover = Find<ConversationCover>("ConversationCover");
        var spinner = cover.GetVisualDescendants().OfType<MaterialCircularProgress>().Single();
        await CheckDrawerClicksAsync(cover, Entry()!, narrow);
        await UntilAsync(() => Lookup<Button>("SubagentCapsule") is { IsEffectivelyVisible: true },
            "parent and agent capsule loaded");
        var capsule = Find<Button>("SubagentCapsule");
        var row = Find<ComposerToolsRow>("InteractionHost");
        IEnumerable<ToolCapsule> Todos() => row.Children.OfType<ToolCapsule>().Where(c => c.Child?.Name == "TodoCapsule");
        bool Ready(string progress) => Todos().Any(c => c.Opacity == 1 && c.IsHitTestVisible &&
            c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == progress));
        await UntilAsync(() => Ready("0 / 1"), "parent Todo settled");
        var detachments = 0;
        capsule.DetachedFromVisualTree += (_, _) => detachments++;
        await ObserveAsync("SubagentCapsule", "child-user");
        await UntilAsync(() => Lookup<Button>("RegenerateMessage") is
            { Tag: "child-answer", IsEffectivelyVisible: true, IsEffectivelyEnabled: true },
            "idle agent reply shows the native regenerate action");
        await ObserveAsync("DrawerToggle", "parent-user");
        Check(detachments == 0 && capsule == Find<Button>("SubagentCapsule"),
            "the family capsule stays mounted while switching both ways");

        async Task ObserveAsync(string button, string destination)
        {
            var opacity = new List<double>();
            var edges = new List<bool>();
            double? removedAt = null;
            var previous = Find<Border>("UserBubble");
            previous.DetachedFromVisualTree += (_, _) => removedAt ??= cover.Opacity;
            void Edge() => edges.Add(cover.Active);
            void Record(object? sender, AvaloniaPropertyChangedEventArgs args)
            {
                if (args.Property == Visual.OpacityProperty) opacity.Add(cover.Opacity);
            }
            int peakTodos = 0;
            void TrackTodos(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
                => peakTodos = Math.Max(peakTodos, Todos().Count());
            row.Children.CollectionChanged += TrackTodos;
            cover.Changed += Edge;
            cover.PropertyChanged += Record;
            try
            {
                Click(button);
                await UntilAsync(() => !cover.Active && Lookup<Border>("UserBubble")?.Tag as string == destination,
                    "settled " + destination);
                await UntilAsync(() => Ready(destination == "child-user" ? "1 / 1" : "0 / 1"), "Todo for " + destination);
                Check(peakTodos == 1, $"only one Todo mounted during switch to {destination}, peak {peakTodos}");
            }
            finally
            {
                row.Children.CollectionChanged -= TrackTodos;
                cover.PropertyChanged -= Record;
                cover.Changed -= Edge;
            }
            // The last frame of the easing curve can be arbitrarily close to 1.
            // Count it as part of the rise until the fully opaque barrier is reached.
            int peak = opacity.IndexOf(1d);
            Check(edges.SequenceEqual([true, false]) && peak > 0 && peak < opacity.Count - 1 &&
                opacity.Take(peak + 1).SequenceEqual(opacity.Take(peak + 1).Order()) &&
                opacity.Skip(peak).SequenceEqual(opacity.Skip(peak).OrderDescending()) &&
                removedAt == 1d && !cover.IsVisible && cover.Opacity == 0 && spinner.IsPaused,
                $"one cover cycle, replacement under opacity 1, spinner released for {destination}");
        }
    }

    private async Task CheckDrawerClicksAsync(ConversationCover cover, Button parent, bool narrow)
    {
        static void Select(Button row) => row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Button Row(string id) => window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "ConversationRow" && b.Tag as string == id);
        var edges = new List<bool>();
        void Track() => edges.Add(cover.Active);
        cover.Changed += Track;
        try
        {
            Select(parent);
            Select(parent);
            Select(parent);
            Check(edges.SequenceEqual([true]), "repeated drawer clicks start one transition before selection");
            await UntilAsync(() => cover.Phase == "settling" && Lookup<Border>("UserBubble")?.Tag is "parent-user",
                "drawer selection mounted under the cover");
            var bubble = Find<Border>("UserBubble");
            if (!narrow) Select(Row("parent"));
            await UntilAsync(() => !cover.Active, "drawer selection settled");
            Check(edges.SequenceEqual([true, false]) && ReferenceEquals(bubble, Find<Border>("UserBubble")),
                "clicking the selected conversation during reveal keeps the mounted messages");
            if (narrow) Click("DrawerToggle");
            Select(Row("parent"));
            Check(!cover.Active && edges.Count == 2, "selected drawer conversation stays idle");
            Select(Row("pages"));
            Select(Row("parent"));
            Check(!cover.Active && ReferenceEquals(bubble, Find<Border>("UserBubble")),
                "returning to the visible conversation cancels the pending switch without reloading");
            if (narrow) Click("DrawerToggle");
            else
            {
                edges.Clear();
                Select(Row("pages"));
                await UntilAsync(() => cover.Phase == "settling" && Lookup<Border>("UserBubble") != bubble,
                    "a different conversation has replaced the parent under the cover");
                Select(Row("parent"));
                Select(Row("parent"));
                await UntilAsync(() => !cover.Active && Lookup<Border>("UserBubble")?.Tag is "parent-user",
                    "the last distinct drawer choice wins");
                Check(edges.SequenceEqual([true, true, false]), "superseded transitions cannot reveal a stale chat");
            }
        }
        finally { cover.Changed -= Track; }
    }
}
