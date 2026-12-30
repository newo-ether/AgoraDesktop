using System;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// ConversationRow: a 40px capsule in a 44px slot with an independently fading action.
public sealed class ConversationRow : Grid
{
    public Button Row { get; }
    public Button More { get; }
    public TextBlock Title { get; }
    public Border Indicator { get; }
    private string _syncState = "";
    private readonly MaterialIcon _sync = new()
    {
        Name = "ConversationSyncStatus", Width = 16, Height = 16, Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center, IsVisible = false
    };
    private bool _reduced;
    private readonly FrameTimer _clock;
    private readonly SplineEasing _paddingEase = MotionClock.Standard;
    private readonly MaterialCircularProgress _spinner;
    private readonly Border _unread;
    private readonly MaterialIcon _question = new() { Width = 18, Height = 18, Data = StreamGeometry.Parse(ChatIcons.QuestionMark) };
    private readonly Grid _body;
    private bool _selected, _hover;
    private double _hoverFrom, _hoverTo, _selectionFrom, _selectionTo;
    private double _hoverValue, _selectionValue, _paddingFrom, _padding;
    private long _hoverStarted, _selectionStarted;

    public ConversationRow(string id, Action select, Action<Control> menu, bool reduced)
    {
        Tag = id; Height = 44; _reduced = reduced;
        Title = new TextBlock { FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Normal, LetterSpacing = .5,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        _spinner = new MaterialCircularProgress(18, 2, reduced);
        _unread = new Border { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(4) };
        _unread.Bind(BackgroundProperty, this.GetResourceObservable("Primary"));
        Indicator = new Border { Width = 18, Height = 18, Margin = new Thickness(8, 0, 0, 0) };
        _body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _body.Children.Add(Title);
        var trailing = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { Indicator, _sync }
        };
        Grid.SetColumn(trailing, 1);
        _body.Children.Add(trailing);
        Row = new MaterialButton { Name = "ConversationRow", Content = _body, Height = 40,
            Margin = new Thickness(0, 2), Padding = new Thickness(16, 0), CornerRadius = new CornerRadius(20),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = id };
        More = MaterialControls.IconButton("ConversationMore", UiText.Get("Options"),
            new MaterialIcon { Width = 20, Height = 20, Data = StreamGeometry.Parse(RoundedIcons.MoreVert) }, 32);
        More.Margin = new Thickness(0, 0, 4, 0);
        More.HorizontalAlignment = HorizontalAlignment.Right;
        More.VerticalAlignment = VerticalAlignment.Center;
        More.Opacity = 0;
        // These properties already have their own frame clock below.
        Row.Transitions = More.Transitions = null;
        Row.Click += (_, e) => { e.Handled = true; select(); };
        Row.ContextRequested += (_, e) => { e.Handled = true; menu(Row); };
        More.Click += (_, e) => { e.Handled = true; menu(More); };
        Children.Add(Row); Children.Add(More);
        _clock = new FrameTimer(this, Paint);
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);
        GotFocus += (_, _) => SetHover(IsPointerOver);
        LostFocus += (_, _) => Dispatcher.UIThread.Post(() => SetHover(IsPointerOver));
        ActualThemeVariantChanged += (_, _) => Paint();
        AttachedToVisualTree += (_, _) => { Paint(); if (_hoverValue != _hoverTo || _selectionValue != _selectionTo) _clock.Start(); };
        DetachedFromVisualTree += (_, _) => _clock.Stop();
    }

    public void Update(string title, bool selected, bool generating, bool unread, string? interaction = null)
    {
        title = title.ReplaceLineEndings(" ").Trim();
        if (title.Length == 0) title = UiText.Get("New Chat");
        AutomationProperties.SetName(More, UiText.Get("Options"));
        Title.Text = title;
        if (_selected != selected)
        {
            _selected = selected; _selectionFrom = _selectionValue; _selectionTo = selected ? 1 : 0;
            _selectionStarted = System.Diagnostics.Stopwatch.GetTimestamp(); _clock.Start();
        }
        Indicator.IsVisible = interaction is not null || generating || unread && !selected;
        Indicator.Child = interaction is not null ? _question : generating ? _spinner : _unread;
        SetPeerStatus(_syncState);
        AutomationProperties.SetName(Indicator, interaction ?? (generating ? UiText.Get("Generating") : UiText.Get("Unread response")));
        Paint();
    }

    public void SetPeerStatus(string status)
    {
        _sync.IsVisible = status.Length != 0;
        if (status != _syncState)
        {
            _syncState = status;
            _sync.Opacity = status == "Synced" ? .65 : 1;
            _sync.Data = status.Length == 0 ? null : StreamGeometry.Parse(status switch
            {
                "Synced" => McpSettingsIcons.CheckCircle,
                "Syncing" or "Transferring attachments" or "Connecting" => SettingsSymbols.Sync,
                "Paused" or "Device sync paused" => "M6 5h4v14H6zm8 0h4v14h-4z",
                _ when IsFailure => McpSettingsIcons.Error,
                _ => RoundedIcons.Schedule
            });
            Paint();
        }
        AutomationProperties.SetName(Row, _sync.IsVisible ? $"{Title.Text}, {UiText.Get(status)}" : Title.Text);
    }

    private bool IsFailure => _syncState is "Sync blocked" or "Attachment unavailable" or
        "Update both devices to sync" or
        "Check sharing on the other device" or "The other device could not apply this chat" or
        "Unsupported chat history" or "Chat exceeds sync limits" or "Storage unavailable";

    public void SetReducedMotion(bool reduced)
    {
        if (_reduced == reduced) return;
        _reduced = reduced;
        _spinner.SetReducedMotion(reduced);
        Paint();
    }

    private void SetHover(bool pointer)
    {
        bool next = pointer || IsKeyboardFocusWithin;
        if (_hover == next) return;
        _hover = next; _paddingFrom = _padding; _hoverFrom = _hoverValue; _hoverTo = next ? 1 : 0;
        _hoverStarted = System.Diagnostics.Stopwatch.GetTimestamp(); _clock.Start(); Paint();
    }

    private void Paint()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double Ratio(long start, double duration) => start == 0 ? 1 : Math.Clamp(
            (double)(now - start) / System.Diagnostics.Stopwatch.Frequency * 1000 / duration, 0, 1);
        double hover = Ratio(_hoverStarted, 200), selection = Ratio(_selectionStarted, 250);
        _hoverValue = _hoverFrom + (_hoverTo - _hoverFrom) * hover;
        _selectionValue = _selectionFrom + (_selectionTo - _selectionFrom) * selection;
        More.Opacity = _hoverValue;
        _padding = _reduced ? _hoverTo : _paddingFrom + (_hoverTo - _paddingFrom) * _paddingEase.Ease(hover);
        Row.Padding = new Thickness(16, 0, 16 + 32 * _padding, 0);
        if (this.TryFindResource("Selection", ActualThemeVariant, out var surface) && surface is ISolidColorBrush selectionBrush &&
            this.TryFindResource("OnSurface", ActualThemeVariant, out var ink) && ink is ISolidColorBrush normalBrush &&
            this.TryFindResource("OnSelection", ActualThemeVariant, out var selectedInk) && selectedInk is ISolidColorBrush selectedBrush)
        {
            Row.Background = new SolidColorBrush(selectionBrush.Color, _selectionValue);
            Color Mix(Color a, Color b) => Color.FromArgb((byte)Math.Round(a.A + (b.A - a.A) * _selectionValue),
                (byte)Math.Round(a.R + (b.R - a.R) * _selectionValue), (byte)Math.Round(a.G + (b.G - a.G) * _selectionValue),
                (byte)Math.Round(a.B + (b.B - a.B) * _selectionValue));
            var foreground = new SolidColorBrush(Mix(normalBrush.Color, selectedBrush.Color));
            Title.Foreground = foreground;
            if (this.TryFindResource("Primary", ActualThemeVariant, out var primary) && primary is ISolidColorBrush accent)
                _sync.Foreground = _spinner.Foreground = _question.Foreground = new SolidColorBrush(Mix(accent.Color, selectedBrush.Color));
            if (IsFailure && this.TryFindResource("Error", ActualThemeVariant, out var error))
                _sync.Foreground = error as IBrush;
            Row.Foreground = foreground; More.Foreground = foreground;
        }
        if (hover >= 1 && selection >= 1) _clock.Stop();
    }
}
