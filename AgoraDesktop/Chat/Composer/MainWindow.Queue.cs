using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ConversationRuntime? _queueOwner;
    private QueuedMessage[] _queued = [];
    private StackPanel? _currentQueue;
    private long _queueRevision;
    private Exception? _lastQueueError;

    private void DetachQueue()
    {
        if (_queueOwner is not null) _queueOwner.QueueChanged -= OnQueueChanged;
        _queueOwner = null;
        _queueRevision++;
        _lastQueueError = null;
        _queued = [];
        _currentQueue = null;
        QueueHost.Children.Clear();
        QueueHost.Transitions = null;
        QueueHost.Height = 0;
    }

    private void ObserveQueue()
    {
        DetachQueue();
        if (_loadingConversation) AttachQueue();
    }

    private void AttachQueue()
    {
        if (_queueOwner?.ConversationId == _conversationId) return;
        _queueOwner = _runtime.Host.OpenConversation(_conversationId);
        _queueOwner.QueueChanged += OnQueueChanged;
        OnQueueChanged();
    }

    private void OnQueueChanged() => Dispatcher.UIThread.Post(async () =>
    {
        var owner = _queueOwner;
        if (_windowClosed || owner is null) return;
        long revision = ++_queueRevision;
        try
        {
            var items = await owner.ReadQueueAsync();
            if (_windowClosed || revision != _queueRevision) return;
            if (owner.PendingGuidanceError is { } error && !ReferenceEquals(error, _lastQueueError))
                Notice(UiText.Get("Queue paused. Press Send to retry."));
            _lastQueueError = owner.PendingGuidanceError;
            if (_queued.SequenceEqual(items)) return;
            _queued = items;
            ShowQueue(owner);
            UpdateCommands();
        }
        catch (ObjectDisposedException) { }
    });

    private void ShowQueue(ConversationRuntime owner)
    {
        if (_currentQueue is { } old)
        {
            old.IsHitTestVisible = old.IsEnabled = false;
            AutomationProperties.SetAccessibilityView(old, AccessibilityView.Raw);
            FadeQueue(old, false);
        }
        _currentQueue = null;
        QueueHost.Transitions = ReducedMotion ? null : new Transitions
        {
            new DoubleTransition { Property = HeightProperty, Duration = TimeSpan.FromMilliseconds(220),
                Easing = MotionClock.Standard }
        };
        QueueHost.Height = _queued.Length * 44;
        if (_queued.Length == 0) return;
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0 };
        _currentQueue = stack;
        foreach (var item in _queued)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,36") };
            var label = new TextBlock { Text = item.Text.ReplaceLineEndings(" "), FontSize = 13, LineHeight = 18, LetterSpacing = 0.1,
                VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
            label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSelection"));
            grid.Children.Add(label);
            if (item.AttachmentCount > 0)
            {
                var attachments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0,0,4,0),
                    VerticalAlignment = VerticalAlignment.Center };
                var clip = new WebIcon { Width = 14, Height = 14, Data = StreamGeometry.Parse(AttachGeometry) };
                var count = new TextBlock { Text = item.AttachmentCount.ToString(), FontSize = 11, LineHeight = 15,
                    LetterSpacing = 0.5, FontWeight = FontWeight.Medium };
                clip.Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("OnSelection"));
                count.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("OnSelection"));
                attachments.Children.Add(clip); attachments.Children.Add(count);
                Grid.SetColumn(attachments, 1); grid.Children.Add(attachments);
            }
            var remove = SettingsControls.Action(WebChatIcons.Close, "Remove");
            remove.Name = "RemoveQueued"; remove.Width = remove.Height = 36;
            remove.Content = ChatIcon(WebChatIcons.Close, 18);
            remove.Bind(ForegroundProperty, this.GetResourceObservable("OnSelection"));
            remove.Click += async (_, _) =>
            {
                if (owner != _queueOwner || stack != _currentQueue) return;
                try { await owner.RemoveQueuedAsync(item.Id); }
                catch (ObjectDisposedException) { }
            };
            Grid.SetColumn(remove, 2); grid.Children.Add(remove);
            var row = new Border { Name = "QueuedMessage", Height = 40, CornerRadius = new CornerRadius(20),
                Margin = new Thickness(0,0,0,4), Padding = new Thickness(16,0,4,0), Child = grid };
            row.Bind(BackgroundProperty, this.GetResourceObservable("Selection"));
            stack.Children.Add(row);
        }
        QueueHost.Children.Add(stack);
        FadeQueue(stack, true);
    }

    private void FadeQueue(StackPanel panel, bool enter)
    {
        double from = panel.Opacity;
        var started = System.Diagnostics.Stopwatch.StartNew();
        FrameTimer? fade = null;
        fade = new FrameTimer(this, () =>
        {
            if (panel.Parent != QueueHost || (enter && panel != _currentQueue)) { fade!.Stop(); return; }
            double progress = Math.Min(1, started.Elapsed.TotalMilliseconds / (enter ? 180 : 140));
            panel.Opacity = from + ((enter ? 1 : 0) - from) * progress;
            if (progress < 1) return;
            fade!.Stop();
            if (!enter) QueueHost.Children.Remove(panel);
        });
        fade.Start();
    }
}
