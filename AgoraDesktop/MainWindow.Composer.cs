using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _composerExpanded;
    private FrameTimer? _composerMotion;
    private bool _composerOpening;

    private void InitializeComposer()
    {
        InitializeLoopBackdrop();
        ComposerHost.SizeChanged += (_, _) => PositionComposerLayers();
        Chat.SizeChanged += (_, _) => PositionComposerLayers();
        DraftInput.AddHandler(KeyDownEvent, ComposerKeyDown, RoutingStrategies.Tunnel);
        DraftInput.AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Enter) _enterDown = false; }, RoutingStrategies.Tunnel, true);
        DraftInput.LostFocus += (_, _) => _enterDown = false;
        if (!ReducedMotion)
        {
            ComposerField.Transitions = new Transitions { new DoubleTransition {
                Property = MinHeightProperty, Duration = TimeSpan.FromMilliseconds(400),
                Easing = MotionClock.Standard } };
        }
        Closed += (_, _) => _composerMotion?.Stop();
        // webui blurs the draft when the tap lands outside the field, so the caret never lingers
        // on an input the user has left; a press inside the field keeps it.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!ReferenceEquals(FocusManager?.GetFocusedElement(), DraftInput)) return;
            if (e.Source is Visual source &&
                (ReferenceEquals(source, DraftInput) || source.GetVisualAncestors().Any(visual => ReferenceEquals(visual, DraftInput)))) return;
            FocusManager?.Focus(null);
        }, RoutingStrategies.Tunnel);
        PositionComposerLayers();
    }

    private void ExpandComposerClick(object? sender, RoutedEventArgs e) => SetComposerExpanded(true);
    private void CollapseComposerClick(object? sender, RoutedEventArgs e) => SetComposerExpanded(false);

    private bool _enterDown;
    private void ComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            bool repeat = _enterDown;
            _enterDown = true;
            if (e.KeyModifiers != KeyModifiers.None ||
                DraftInput.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>()
                    .Any(p => !string.IsNullOrEmpty(p.PreeditText))) return;
            e.Handled = true;
            if (!repeat && SendButton.IsEnabled && !ComposerLocked && !ShouldStop)
                SendOrStop(DraftInput, e);
            return;
        }
        if (e.Key == Key.Escape && _composerExpanded)
        {
            SetComposerExpanded(false);
            e.Handled = true;
        }
    }

    private void SetComposerExpanded(bool expanded)
    {
        if (_composerExpanded == expanded || _composerOpening) return;
        _composerMotion?.Stop();
        _composerExpanded = expanded;
        ComposerHost.VerticalAlignment = expanded ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        ComposerHost.Margin = expanded ? new Thickness(0, 68, 0, 0) : default;
        ComposerHost.Padding = new Thickness(8, expanded ? 8 : 12, 8, 8);
        ComposerBackdrop.IsVisible = expanded;
        ComposerLayout.RowDefinitions = new RowDefinitions(expanded ? "Auto,Auto,*,Auto" : "Auto,Auto,Auto,Auto");
        ComposerField.RowDefinitions = new RowDefinitions(expanded ? "Auto,*" : "Auto,Auto");
        DraftInput.MaxHeight = expanded ? double.PositiveInfinity : 162;
        ExpandComposer.IsVisible = !expanded;
        CollapseComposer.IsVisible = true;
        ExpandComposer.IsHitTestVisible = !expanded;
        CollapseComposer.IsHitTestVisible = expanded;
        double headerFrom = ComposerHeaderSpacer.Height;
        double collapseFrom = CollapseComposer.Opacity;
        ComposerHeaderSpacer.Height = expanded ? 44 : headerFrom;
        if (ReducedMotion)
        {
            ComposerOuterSpacer.Height = 0;
            ComposerHeaderSpacer.Height = expanded ? 44 : 0;
            CollapseComposer.Opacity = expanded ? 1 : 0;
            CollapseComposer.IsVisible = expanded;
            PositionComposerLayers();
            DraftInput.Focus();
            return;
        }

        _composerOpening = expanded;
        ComposerOuterSpacer.Height = expanded ? 44 : 0;
        var started = DateTime.UtcNow;
        var expansion = MotionClock.Bezier(.15, .5, .25, 1);
        var fading = MotionClock.Standard;
        _composerMotion = new FrameTimer(this, () =>
        {
            double elapsed = (DateTime.UtcNow - started).TotalMilliseconds;
            double fade = fading.Ease(Math.Min(1, elapsed / 250));
            if (expanded) ComposerOuterSpacer.Height = 44 * (1 - expansion.Ease(Math.Min(1, elapsed / 400)));
            else ComposerHeaderSpacer.Height = headerFrom * (1 - fade);
            CollapseComposer.Opacity = collapseFrom + ((expanded ? 1 : 0) - collapseFrom) * fade;
            if (elapsed < (expanded ? 400 : 250)) return;
            _composerMotion?.Stop();
            _composerOpening = false;
            ComposerOuterSpacer.Height = 0;
            ComposerHeaderSpacer.Height = expanded ? 44 : 0;
            CollapseComposer.IsVisible = expanded;
        });
        _composerMotion.Start();
        PositionComposerLayers();
        DraftInput.Focus();
    }

    private void PositionComposerLayers()
    {
        if (ComposerHost is null || MessageColumn is null) return;
        bool expanded = _composerExpanded;
        double top = TitleCapsule.TranslatePoint(default, Chat)?.Y + TitleCapsule.Bounds.Height + 8 ?? 68;
        if (expanded) ComposerHost.Margin = new Thickness(0, top, 0, 0);
        ComposerBackdrop.Margin = new Thickness(0, top, 0, 0);
        double bottom = expanded ? 8 : ComposerHost.Bounds.Height + 8;
        MessageColumn.Margin = new Thickness(8, 140, 8, bottom);
        Snackbar.Margin = new Thickness(0, 0, 0, bottom - 8 + 2);
        InteractionHost.Margin = new Thickness(12, 0, 12, Math.Max(0, ComposerHost.Bounds.Height - 4));
        // ChatWelcomeContent positions the top of the headline using half the 64dp app bar.
        double welcomeTop = Math.Max(0, (Chat.Bounds.Height + 32 - ComposerHost.Bounds.Height) / 2);
        Welcome.Margin = new Thickness(24, welcomeTop, 24, 0);
        UpdateScrollBottom();
    }
}
