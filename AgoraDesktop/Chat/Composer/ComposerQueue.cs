using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Agora.Execution;

namespace AgoraDesktop;

// ComposerStatusColumn keys the whole stack by ordered IDs. Measure both snapshots
// at full height so only the space reserved above the text field changes size.
public sealed class ComposerQueue : Panel
{
    private sealed class Layer(string[] ids) : StackPanel
    {
        public readonly string[] Ids = ids;
        private double _from;
        private long _start;

        public void Fade(bool entering)
        {
            _from = Opacity;
            _start = 0;
            IsHitTestVisible = IsEnabled = entering;
            ZIndex = entering ? 1 : 0;
            AutomationProperties.SetAccessibilityView(this, entering ? AccessibilityView.Default : AccessibilityView.Raw);
        }

        public bool Advance(long now)
        {
            if (_start == 0) _start = now;
            var progress = Math.Min(1, Stopwatch.GetElapsedTime(_start, now).TotalMilliseconds / (IsEnabled ? 180 : 140));
            Opacity = IsEnabled ? _from + (1 - _from) * progress : _from * (1 - progress);
            return progress < 1;
        }
    }

    private readonly FrameTimer _frames;
    private readonly Avalonia.Animation.Easings.SplineEasing _ease = MotionClock.Standard;
    private Layer? _current;
    private long _started;
    private double _from, _target, _height;
    private bool _reduced, _pendingLayout;

    public ComposerQueue()
    {
        _frames = new FrameTimer(this, Tick);
        DetachedFromVisualTree += (_, _) =>
        {
            _frames.Stop();
            for (int i = Children.Count - 1; i >= 0; i--)
                if (Children[i] != _current) Children.RemoveAt(i);
            if (_current != null) _current.Opacity = 1;
            _height = _target;
        };
    }

    internal StackPanel? Current => _current;

    internal void Reset()
    {
        _frames.Stop();
        _current = null;
        _pendingLayout = false;
        _height = _target = _from = 0;
        Children.Clear();
        InvalidateMeasure();
    }

    internal void SetReducedMotion(bool reduced)
    {
        _reduced = reduced;
        if (reduced && _height != _target)
        {
            _height = _target;
            InvalidateMeasure();
        }
    }

    internal StackPanel? Present(string[] ids)
    {
        if (_current != null && _current.Ids.SequenceEqual(ids)) return _current;
        _current?.Fade(false);
        _current = null;
        if (ids.Length != 0)
        {
            // A -> B -> A may return to a still-fading layer.
            _current = Children.OfType<Layer>().FirstOrDefault(layer => layer.Ids.SequenceEqual(ids));
            if (_current == null)
            {
                _current = new Layer(ids) { Opacity = 0 };
                Children.Add(_current);
            }
            _current.Fade(true);
        }
        _pendingLayout = true;
        InvalidateMeasure();
        return _current;
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(available.Width, double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
        }
        double natural = _current?.DesiredSize.Height ?? 0;
        if (_target != natural)
        {
            _from = _height;
            _target = natural;
            _started = 0;
            if (_reduced || !IsLoaded) _height = natural;
            else _frames.Start();
        }
        if (_pendingLayout)
        {
            _pendingLayout = false;
            _frames.Start();
        }
        return new Size(width, _height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            var height = child.DesiredSize.Height;
            child.Arrange(new Rect(0, finalSize.Height - height, finalSize.Width, height));
        }
        return finalSize;
    }

    private void Tick()
    {
        // The first frame after measuring owns both clocks. Processing a receipt and
        // building a new stack must not consume the outgoing layer's fade budget.
        if (_pendingLayout) return;
        var now = Stopwatch.GetTimestamp();
        bool fading = false;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var layer = (Layer)Children[i];
            if (layer.Advance(now)) fading = true;
            else if (layer != _current) Children.RemoveAt(i);
        }
        if (_height != _target)
        {
            if (_started == 0) _started = now;
            var progress = Stopwatch.GetElapsedTime(_started, now).TotalMilliseconds / 220;
            _height = progress >= 1 ? _target : _from + (_target - _from) * _ease.Ease(progress);
            InvalidateMeasure();
        }
        if (!fading && _height == _target) _frames.Stop();
    }

    private ComposerQueueWatch? watch;
    private Func<string, Action<ComposerQueueWatch>, ComposerQueueWatch> watchQueue = null!;

    internal void Initialize(Func<string, Action<ComposerQueueWatch>, ComposerQueueWatch> subscribe) =>
        watchQueue = subscribe;

    internal bool HasItems => watch?.HasItems == true;
    internal event Action? ItemsChanged;
    internal event Action<string>? Notice;

    internal void Disconnect()
    {
        watch?.Dispose();
        watch = null;
        Reset();
    }

    // A selection starts a new subscription even for the same conversation.
    // Admission of a first message starts observing a new chat lazily.
    internal ComposerQueueWatch Observe(string conversationId)
    {
        if (watch?.ConversationId == conversationId) return watch;
        Disconnect();
        return watch = watchQueue(conversationId, OnInvalidated);
    }

    private void OnInvalidated(ComposerQueueWatch owner) => Dispatcher.UIThread.Post(async () =>
    {
        if (watch != owner) return;
        try
        {
            var change = await owner.ReadAsync();
            if (change == null || watch != owner) return;
            if (change.Paused) Notice?.Invoke(UiText.Get("Queue paused. Press Send to retry."));
            if (change.Items is { } items && watch == owner) ShowQueue(owner, items);
        }
        catch (Exception error)
        {
            if (watch == owner)
                Notice?.Invoke(UiText.Detail(UiText.Get("Could not read conversation"), error.GetType().Name));
        }
    });

    private void ShowQueue(ComposerQueueWatch owner, QueuedMessage[] items)
    {
        ItemsChanged?.Invoke();
        if (watch != owner) return;
        var stack = Present(items.Select(item => item.Id).ToArray());
        if (stack == null) return;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (i == stack.Children.Count)
            {
                var row = new QueueRow();
                row.Remove.Click += async (_, _) =>
                {
                    if (owner != watch || stack != Current) return;
                    try { await owner.RemoveAsync(item.Id); }
                    catch (Exception error)
                    {
                        if (owner == watch)
                            Notice?.Invoke(UiText.Detail(UiText.Get("Could not change message"), error.GetType().Name));
                    }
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
        internal readonly Button Remove = SettingsControls.Action(ChatIcons.Close, "Remove");

        public QueueRow()
        {
            Name = "QueuedMessage";
            Height = 40;
            CornerRadius = new CornerRadius(20);
            Margin = new Thickness(0, 0, 0, 4);
            Padding = new Thickness(16, 0, 4, 0);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,36") };
            var clip = new MaterialIcon { Width = 14, Height = 14, Data = StreamGeometry.Parse(ChatIcons.AttachFile) };
            _attachments.Children.Add(clip);
            _attachments.Children.Add(_count);
            Remove.Name = "RemoveQueued";
            Remove.Width = Remove.Height = 36;
            Remove.Content = new MaterialIcon { Data = StreamGeometry.Parse(ChatIcons.Close), Width = 18, Height = 18, Viewport = 24 };
            Grid.SetColumn(_attachments, 1);
            Grid.SetColumn(Remove, 2);
            grid.Children.Add(_label);
            grid.Children.Add(_attachments);
            grid.Children.Add(Remove);
            Child = grid;
            var foreground = this.GetResourceObservable("OnSelection");
            _label.Bind(TextBlock.ForegroundProperty, foreground);
            clip.Bind(MaterialIcon.ForegroundProperty, foreground);
            _count.Bind(TextBlock.ForegroundProperty, foreground);
            Remove.Bind(Button.ForegroundProperty, foreground);
            this.Bind(Border.BackgroundProperty, this.GetResourceObservable("Selection"));
        }

        public void Update(QueuedMessage item)
        {
            _label.Text = item.Text.ReplaceLineEndings(" ");
            _attachments.IsVisible = item.AttachmentCount > 0;
            _count.Text = item.AttachmentCount.ToString();
        }
    }
}
