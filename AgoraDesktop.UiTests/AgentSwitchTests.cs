using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private async Task CheckAgentSwitchesAsync(bool narrow)
    {
        if (narrow) Click("DrawerToggle");
        Button? Entry() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Name == "ConversationRow" && b.Tag is "parent");
        await UntilAsync(() => Entry() is { IsEffectivelyVisible: true }, "parent conversation listed");
        var cover = Find<WebConversationCover>("ConversationCover");
        var spinner = cover.GetVisualDescendants().OfType<WebCircularProgress>().Single();
        Entry()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => !cover.Active && Lookup<Border>("UserBubble")?.Tag is "parent-user" &&
            Lookup<Button>("SubagentCapsule") is { IsEffectivelyVisible: true }, "parent and agent capsule loaded");
        var capsule = Find<Button>("SubagentCapsule");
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
            cover.Changed += Edge;
            cover.PropertyChanged += Record;
            try
            {
                Click(button);
                await UntilAsync(() => !cover.Active && Lookup<Border>("UserBubble")?.Tag as string == destination,
                    "settled " + destination);
            }
            finally
            {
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
}
