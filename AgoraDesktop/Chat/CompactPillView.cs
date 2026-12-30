using System;
using System.Diagnostics;
using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class CompactPillView : MaterialButton
{
    // ContextCompactPill in MessageItem.kt: Surface shape 100 dp, 240 ms FastOutSlowIn
    // color/size/crossfade transitions. The mark crossfades between the 18 dp spinner and
    // the rounded state icon; AnimatedContent fades the label while its SizeTransform
    // animates the pill width. Reduced motion snaps both.
    private const double MotionMilliseconds = 240;
    private const string CompressGeometry = "M4 10c0 .55.45 1 1 1h14c.55 0 1-.45 1-1s-.45-1-1-1H5c-.55 0-1 .45-1 1m10.79-6H13V2c0-.55-.45-1-1-1s-1 .45-1 1v2H9.21a.5.5 0 0 0-.36.85l2.79 2.79c.2.2.51.2.71 0l2.79-2.79c.32-.31.1-.85-.35-.85M9.21 19H11v2c0 .55.45 1 1 1s1-.45 1-1v-2h1.79c.45 0 .67-.54.35-.85l-2.79-2.79c-.2-.2-.51-.2-.71 0l-2.79 2.79a.5.5 0 0 0 .36.85M5 14h14c.55 0 1-.45 1-1s-.45-1-1-1H5c-.55 0-1 .45-1 1s.45 1 1 1";
    private const string StopCircleGeometry = "F0 M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m3 14H9c-.55 0-1-.45-1-1V9c0-.55.45-1 1-1h6c.55 0 1 .45 1 1v6c0 .55-.45 1-1 1";
    private const string ErrorGeometry = "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10s10-4.48 10-10S17.52 2 12 2m0 11c-.55 0-1-.45-1-1V8c0-.55.45-1 1-1s1 .45 1 1v4c0 .55-.45 1-1 1m1 4h-2v-2h2z";

    private readonly Grid _markSlot;
    private readonly Grid _labelSlot;
    private TextBlock _label;
    private TextBlock? _labelOutgoing;
    private Control? _mark;
    private Control? _markOutgoing;
    private readonly SplineEasing _ease = MotionClock.Standard;
    private readonly FrameTimer _motion;
    private long _started;
    private double _fromWidth, _toWidth;
    private string _presentation = "";
    private string _labelText = "";
    private Size _lastSize;
    public StoredMessage Row { get; private set; }
    private IDisposable? _fill, _ink;

    public CompactPillView(StoredMessage row, Button actions, bool reducedMotion)
    {
        Row = row;
        Name = "CompactPill";
        CornerRadius = new CornerRadius(100);
        Padding = new Thickness(7, 0);
        MinHeight = 42;
        Margin = new Thickness(0, 8);
        HorizontalAlignment = HorizontalAlignment.Center;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("32,7,*,7,32"), MinHeight = 42 };
        _markSlot = new Grid { Width = 32, Height = 32, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new CrossfadeSurface(_markSlot));
        _labelSlot = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _label = MakeLabel();
        _labelSlot.Children.Add(_label);
        var labels = new CrossfadeSurface(_labelSlot);
        Grid.SetColumn(labels, 2); header.Children.Add(labels);
        Content = header;
        actions.Classes.Add("compactAction");
        Grid.SetColumn(actions, 4); header.Children.Add(actions);
        // The trailing IconButton rides the Surface content colour, never primary.
        actions.Bind(ForegroundProperty, this.GetObservable(ForegroundProperty));
        SizeChanged += (_, e) => _lastSize = e.NewSize;
        _motion = new FrameTimer(this, TickMotion);
        Update(row, reducedMotion);
        if (!reducedMotion)
            Transitions = new Transitions
            {
                // animateColor(tween(240)) from ContextCompactPill.
                new BrushTransition { Property = BackgroundProperty, Duration = TimeSpan.FromMilliseconds(MotionMilliseconds), Easing = _ease },
                new BrushTransition { Property = ForegroundProperty, Duration = TimeSpan.FromMilliseconds(MotionMilliseconds), Easing = _ease }
            };
        DetachedFromVisualTree += (_, _) => FinishMotion();
    }

    private static TextBlock MakeLabel() => new()
    {
        FontSize = 13, LineHeight = 18, LetterSpacing = .1, FontWeight = FontWeight.Medium,
        TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left
    };

    internal static bool Running(StoredMessage row) =>
        row.Status is not (StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error);

    public void Update(StoredMessage row, bool reducedMotion)
    {
        Row = row;
        bool running = CompactPillView.Running(row);
        string presentation = running ? "running" : row.Status switch
        {
            StoredMessageStatus.Success => "success",
            StoredMessageStatus.Stopped => "stopped",
            _ => "error"
        };
        string text = UiText.Get(running ? "Compacting context\u2026" : row.Status switch
        {
            StoredMessageStatus.Success => "Context Compact",
            StoredMessageStatus.Stopped => "Compact stopped",
            _ => "Compact error"
        });
        bool initialized = _presentation.Length != 0;
        bool presentationChanged = initialized && _presentation != presentation;
        if (initialized && !presentationChanged)
        {
            _labelText = text;
            if (_label.Text != text) _label.Text = text;
            return;
        }
        _presentation = presentation;
        _labelText = text;
        bool error = row.Status == StoredMessageStatus.Error;
        ApplyColors(error);
        Control newMark = BuildMark(presentation, error, reducedMotion);
        if (!presentationChanged || reducedMotion || TopLevel.GetTopLevel(this) is null)
        {
            FinishMotion();
            _label.Text = text;
            _label.Opacity = 1;
            _labelSlot.Children.Clear();
            _labelSlot.Children.Add(_label);
            _mark = newMark;
            newMark.Opacity = 1;
            _markSlot.Children.Clear();
            _markSlot.Children.Add(newMark);
            Width = double.NaN;
            return;
        }
        double from = _lastSize.Width > 0 ? _lastSize.Width : double.IsNaN(Width) || Width <= 0 ? Bounds.Width : Width;
        FinishMotion();
        var outgoingLabel = _label;
        var incomingLabel = MakeLabel();
        incomingLabel.Text = text;
        outgoingLabel.Opacity = 1;
        incomingLabel.Opacity = 0;
        _labelSlot.Children.Clear();
        _labelSlot.Children.Add(outgoingLabel);
        _labelSlot.Children.Add(incomingLabel);
        _label = incomingLabel;
        _labelOutgoing = outgoingLabel;
        double target = NaturalWidth(incomingLabel);
        if (from <= 0) from = target;
        var outgoingMark = _mark;
        if (outgoingMark is not null) outgoingMark.Opacity = 1;
        newMark.Opacity = 0;
        _markSlot.Children.Clear();
        if (outgoingMark is not null) _markSlot.Children.Add(outgoingMark);
        _markSlot.Children.Add(newMark);
        _mark = newMark;
        _markOutgoing = outgoingMark;
        _fromWidth = from;
        _toWidth = target;
        _started = Stopwatch.GetTimestamp();
        Width = from;
        _motion.Start();
    }

    private void ApplyColors(bool error)
    {
        Classes.Set("compactError", error);
        _fill?.Dispose();
        _ink?.Dispose();
        _fill = Bind(BackgroundProperty, this.GetResourceObservable(error ? "CompactErrorFill" : "Selection"));
        _ink = Bind(ForegroundProperty, this.GetResourceObservable(error ? "CompactErrorInk" : "OnSelection"));
    }

    private static Control BuildMark(string presentation, bool error, bool reducedMotion)
    {
        Control mark;
        if (presentation == "running")
        {
            var spinner = new MaterialCircularProgress(18, 2, reducedMotion)
            {
                Width = 18, Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable(error ? "Muted" : "OnSelection"));
            mark = spinner;
        }
        else
        {
            string geometry = presentation switch
            {
                "error" => ErrorGeometry,
                "stopped" => StopCircleGeometry,
                _ => CompressGeometry
            };
            var icon = new MaterialIcon
            {
                Width = 18, Height = 18, Viewport = 24, Data = StreamGeometry.Parse(geometry),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(error ? "Muted" : "OnSelection"));
            mark = icon;
        }
        mark.Opacity = 1;
        return mark;
    }

    private double NaturalWidth(TextBlock label)
    {
        label.Measure(Size.Infinity);
        // 7 dp leading, the 32 dp mark, 7 dp, the label, then the 7 dp gap plus the
        // 32 dp MoreVert IconButton, mirroring the phone's Row.
        return Math.Ceiling(label.DesiredSize.Width + 32 + 7 + 7 + 32 + Padding.Left + Padding.Right +
            BorderThickness.Left + BorderThickness.Right);
    }

    private void TickMotion()
    {
        double elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        double progress = Math.Clamp(elapsed / MotionMilliseconds, 0, 1);
        double eased = _ease.Ease(progress);
        Width = _fromWidth + (_toWidth - _fromWidth) * eased;
        if (_labelOutgoing is not null) _labelOutgoing.Opacity = 1 - eased;
        _label.Opacity = eased;
        if (_markOutgoing is not null) _markOutgoing.Opacity = 1 - eased;
        if (_mark is not null) _mark.Opacity = eased;
        if (progress >= 1) FinishMotion();
    }

    private void FinishMotion()
    {
        _motion.Stop();
        Width = double.NaN;
        _labelSlot.Children.Clear();
        _label.Opacity = 1;
        _labelSlot.Children.Add(_label);
        _labelOutgoing = null;
        _markSlot.Children.Clear();
        if (_mark is not null)
        {
            _mark.Opacity = 1;
            _markSlot.Children.Add(_mark);
        }
        _markOutgoing = null;
    }
}

internal sealed class CompactDetails : StackPanel
{
    public string MessageId { get; }
    private bool _waiting;
    private readonly MarkdownView _markdown = new(true);
    private readonly TextBlock _pending = new()
    {
        Name = "CompactPending", Text = UiText.Get("Context compacting…"), IsHitTestVisible = false,
        FontSize = 13, LineHeight = 20.9, Margin = new Thickness(0, 8, 0, 0), Opacity = 0
    };
    private readonly TextBlock _error = new()
    {
        Name = "CompactDetailError", TextWrapping = TextWrapping.Wrap, Opacity = .55,
        FontSize = 16, LineHeight = 24, Margin = new Thickness(0, 8, 0, 4)
    };

    public CompactDetails(StoredMessage row, bool reducedMotion)
    {
        MessageId = row.Id;
        _pending.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Primary"));
        _error.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        if (!reducedMotion)
            _pending.Transitions = new Transitions { new DoubleTransition
                { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) } };
        Children.Add(new Grid { Children = { _markdown, _pending } });
        Children.Add(_error);
        _pending.Loaded += (_, _) => _pending.Opacity = _waiting ? 1 : 0;
        Update(row);
    }

    public void Update(StoredMessage row)
    {
        var payload = row.Payload.Element;
        string Text(string field, string fallback = "") => payload.TryGetProperty(field, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
        string text = Text("text");
        bool running = CompactPillView.Running(row);
        bool waiting = running && string.IsNullOrWhiteSpace(text);
        _waiting = waiting;
        if (_pending.IsLoaded) _pending.Opacity = waiting ? 1 : 0;
        _markdown.Update(text, running);
        _error.Text = Text("statusDetail", Text("error", UiText.Get("Generation failed")));
        _error.IsVisible = row.Status == StoredMessageStatus.Error && !string.IsNullOrWhiteSpace(_error.Text);
    }
}
