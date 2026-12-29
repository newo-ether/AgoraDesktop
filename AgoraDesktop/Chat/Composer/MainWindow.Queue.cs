using System;
using System.Linq;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ComposerQueueWatch? _queue;
    private bool HasQueuedMessages => _queue?.HasItems == true;

    private void DetachQueue()
    {
        _queue?.Dispose();
        _queue = null;
        QueueHost.Reset();
    }

    private void ObserveQueue()
    {
        DetachQueue();
        if (_loadingConversation) AttachQueue();
    }

    private void AttachQueue()
    {
        if (_queue?.ConversationId == _conversationId) return;
        _queue?.Dispose();
        _queue = new ComposerQueueWatch(_runtime, _conversationId, owner =>
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var change = await owner.ReadAsync();
                    if (change == null || _windowClosed || _closingRuntime || _queue != owner) return;
                    if (change.Paused) Notice(UiText.Get("Queue paused. Press Send to retry."));
                    if (change.Items is { } items) ShowQueue(owner, items);
                }
                catch (Exception error)
                {
                    if (!_windowClosed && !_closingRuntime && _queue == owner)
                        Notice(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name));
                }
            }));
    }

    private void ShowQueue(ComposerQueueWatch owner, QueuedMessage[] items)
    {
        if (_closingRuntime || _windowClosed || _queue != owner) return;
        UpdateCommands();
        var stack = QueueHost.Present(items.Select(item => item.Id).ToArray());
        if (stack == null) return;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (i == stack.Children.Count)
            {
                var row = new QueueRow(this);
                row.Remove.Click += async (_, _) =>
                {
                    if (owner != _queue || stack != QueueHost.Current) return;
                    await owner.RemoveAsync(item.Id);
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

        public QueueRow(Control window)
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
