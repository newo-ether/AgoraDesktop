using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ConversationRuntime? _queueOwner;
    private QueuedMessage[] _queued = [];
    private long _queueRevision;
    private Exception? _lastQueueError;

    private void DetachQueue()
    {
        if (_queueOwner is not null) _queueOwner.QueueChanged -= OnQueueChanged;
        _queueOwner = null;
        _queueRevision++;
        _lastQueueError = null;
        _queued = [];
        QueueHost.Reset();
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
        var stack = QueueHost.Present(_queued.Select(item => item.Id).ToArray());
        if (stack == null) return;
        for (int i = 0; i < _queued.Length; i++)
        {
            var item = _queued[i];
            if (i == stack.Children.Count)
            {
                var row = new QueueRow(this);
                row.Remove.Click += async (_, _) =>
                {
                    if (owner != _queueOwner || stack != QueueHost.Current) return;
                    try { await owner.RemoveQueuedAsync(item.Id); }
                    catch (ObjectDisposedException) { }
                };
                stack.Children.Add(row);
            }
            ((QueueRow)stack.Children[i]).Update(item);
        }
    }

    private sealed class QueueRow : Border
    {
        private readonly TextBlock _label = new() { FontSize = 13, LineHeight = 18, LetterSpacing = 0.1,
            VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly StackPanel _attachments = new() { Orientation = Orientation.Horizontal, Spacing = 2,
            Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _count = new() { FontSize = 11, LineHeight = 15, LetterSpacing = 0.5, FontWeight = FontWeight.Medium };
        internal readonly Button Remove = SettingsControls.Action(WebChatIcons.Close, "Remove");

        public QueueRow(MainWindow window)
        {
            Name = "QueuedMessage";
            Height = 40;
            CornerRadius = new CornerRadius(20);
            Margin = new Thickness(0, 0, 0, 4);
            Padding = new Thickness(16, 0, 4, 0);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,36") };
            var clip = new WebIcon { Width = 14, Height = 14, Data = StreamGeometry.Parse(AttachGeometry) };
            _attachments.Children.Add(clip);
            _attachments.Children.Add(_count);
            Remove.Name = "RemoveQueued";
            Remove.Width = Remove.Height = 36;
            Remove.Content = ChatIcon(WebChatIcons.Close, 18);
            Grid.SetColumn(_attachments, 1);
            Grid.SetColumn(Remove, 2);
            grid.Children.Add(_label);
            grid.Children.Add(_attachments);
            grid.Children.Add(Remove);
            Child = grid;
            var foreground = window.GetResourceObservable("OnSelection");
            _label.Bind(TextBlock.ForegroundProperty, foreground);
            clip.Bind(WebIcon.ForegroundProperty, foreground);
            _count.Bind(TextBlock.ForegroundProperty, foreground);
            Remove.Bind(ForegroundProperty, foreground);
            this.Bind(BackgroundProperty, window.GetResourceObservable("Selection"));
        }

        public void Update(QueuedMessage item)
        {
            _label.Text = item.Text.ReplaceLineEndings(" ");
            _attachments.IsVisible = item.AttachmentCount > 0;
            _count.Text = item.AttachmentCount.ToString();
        }
    }
}
