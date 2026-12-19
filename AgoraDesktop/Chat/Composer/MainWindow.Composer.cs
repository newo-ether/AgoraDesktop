using System;
using System.Linq;
using Avalonia;
using System.Diagnostics;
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
        DraftInput.SetValue(Control.ContextFlyoutProperty, null);
        DraftInput.ContextRequested += DraftInputContextRequested;
        Closed += (_, _) => _composerMotion?.Stop();
        PositionComposerLayers();
    }

    private void DraftInputContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        OpenMessageMenu(DraftInput,
        [
            new("ComposerCut", "Cut", RoundedIcons.ContentCut, () => DraftInput.Cut(), DraftInput.CanCut),
            new("ComposerCopy", "Copy", RoundedIcons.ContentCopy, () => DraftInput.Copy(), DraftInput.CanCopy),
            new("ComposerPaste", "Paste", RoundedIcons.ContentPaste, () => DraftInput.Paste(), DraftInput.CanPaste),
            new("ComposerSelectAll", "Select All", RoundedIcons.SelectAll, () => DraftInput.SelectAll(), !string.IsNullOrEmpty(DraftInput.Text))
        ], above: !_composerExpanded);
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
        ComposerTravel.SetExpanded(expanded);
        _composerExpanded = expanded;
        ComposerHost.VerticalAlignment = expanded ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
        ComposerHost.Margin = expanded ? new Thickness(0, 68, 0, 0) : default;
        ComposerHost.Padding = new Thickness(8, expanded ? 8 : 12, 8, 8);
        ComposerBackdrop.IsVisible = expanded;
        ComposerLayout.RowDefinitions = new RowDefinitions(expanded ? "Auto,Auto,*,Auto" : "Auto,Auto,Auto,Auto");
        ComposerField.RowDefinitions = new RowDefinitions(expanded ? "Auto,*" : "Auto,Auto");
        DraftInput.MaxHeight = expanded ? double.PositiveInfinity : 162;
        ExpandComposer.IsVisible = !expanded;
        ExpandComposer.Opacity = 0;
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
            ExpandComposer.Opacity = expanded ? 0 : 1;
            CollapseComposer.Opacity = expanded ? 1 : 0;
            CollapseComposer.IsVisible = expanded;
            PositionComposerLayers();
            DraftInput.Focus();
            return;
        }

        _composerOpening = expanded;
        ComposerOuterSpacer.Height = expanded ? 44 : 0;
        long started = Stopwatch.GetTimestamp();
        var expansion = MotionClock.Bezier(.15, .5, .25, 1);
        var fading = MotionClock.Standard;
        _composerMotion = new FrameTimer(this, () =>
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            double fade = fading.Ease(Math.Min(1, elapsed / 250));
            if (expanded) ComposerOuterSpacer.Height = 44 * (1 - expansion.Ease(Math.Min(1, elapsed / 400)));
            else
            {
                ComposerHeaderSpacer.Height = headerFrom * (1 - fade);
                ExpandComposer.Opacity = fade;
            }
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
        MessageColumn.Margin = new Thickness(8, 140, 8, bottom + InteractionHost.Inset);
        Snackbar.Margin = new Thickness(0, 0, 0, bottom - 8 + 2);
        InteractionHost.Margin = new Thickness(4, 0, 4, Math.Max(0, ComposerHost.Bounds.Height - 12));
        // ChatWelcomeContent positions the top of the headline using half the 64dp app bar.
        double welcomeTop = Math.Max(0, (Chat.Bounds.Height + 32 - ComposerHost.Bounds.Height) / 2);
        Welcome.Margin = new Thickness(24, welcomeTop, 24, 0);
        UpdateScrollBottom();
    }
}
