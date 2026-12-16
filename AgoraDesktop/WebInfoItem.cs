using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public sealed class WebInfoItem : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    private readonly TextBlock _title = new() { FontSize = 12, LineHeight = 17,
        FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly WebCrossfadeText _summary = new("", 12, 17, FontWeight.Normal);
    private readonly WebSummaryFade _fade;
    private readonly Grid _layout;
    private readonly WebIcon _icon = new() { Width = 16, Height = 16 };
    private readonly WebIcon _arrow = new() { Width = 16, Height = 16,
        Data = StreamGeometry.Parse("M9.29 6.71 C8.9 7.1 8.9 7.73 9.29 8.12 L13.17 12 L9.29 15.88 C8.9 16.27 8.9 16.9 9.29 17.29 C9.68 17.68 10.31 17.68 10.7 17.29 L15.29 12.7 C15.68 12.31 15.68 11.68 15.29 11.29 L10.7 6.7 C10.32 6.32 9.68 6.32 9.29 6.71 z") };
    private string? _state;
    private string _previous = "";
    private int _sourceStart;
    private JsonElement _segment;
    private StoredMessage _row = null!;
    private readonly Action<StoredMessage, JsonElement> _open;

    public WebInfoItem(Action<StoredMessage, JsonElement> open)
    {
        _open = open;
        _fade = new WebSummaryFade(_summary.Current);
        _title.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        _summary.Current.Bind(ForegroundProperty, this.GetResourceObservable("ActionInk"));
        _layout = new Grid { ColumnDefinitions = new ColumnDefinitions("0,0,*,0,0"),
            Children = { _icon, _arrow } };
        var labels = new StackPanel { Children = { _title, _summary } };
        Grid.SetColumn(labels, 2); Grid.SetColumn(_arrow, 4); _layout.Children.Add(labels);
        _icon.Bind(ForegroundProperty, this.GetResourceObservable("CardInk"));
        _arrow.Bind(ForegroundProperty, this.GetResourceObservable("DisclosureInk"));
        Content = _layout;
        _icon.IsVisible = _arrow.IsVisible = false;
        Classes.Add("preview"); Padding = new Thickness(10, 8); CornerRadius = new CornerRadius(18);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        MinHeight = 0;
        Click += (_, e) => { e.Handled = true; _open(_row, _segment); };
    }

    public void SetCompact(bool compact, CornerRadius corners)
    {
        Padding = compact ? new Thickness(10, 8) : new Thickness(10);
        CornerRadius = corners;
        _layout.ColumnDefinitions = new ColumnDefinitions(compact ? "0,0,*,0,0" : "16,8,*,8,16");
        _icon.IsVisible = _arrow.IsVisible = !compact;
    }

    public void Update(StoredMessage row, JsonElement segment, string title, string summary, bool tool, bool streaming, bool reduced)
    {
        _row = row; _segment = segment;
        Tag = row.Id;
        if (Name is null) Name = tool ? "ToolDetail" : "ThoughtDetail";
        _title.Text = title;
        bool transcription = segment.TryGetProperty("type", out var type) && type.GetString() == "transcription";
        _icon.Viewport = tool || transcription ? 24 : 960;
        _icon.Data = StreamGeometry.Parse(tool ?
            "M12.09 2.91 C10.08 0.9 7.07 0.49 4.65 1.67 L8.28 5.3 C8.67 5.69 8.67 6.32 8.28 6.71 L6.69 8.3 C6.3 8.7 5.67 8.7 5.28 8.3 L1.65 4.67 C0.48 7.1 0.89 10.09 2.9 12.1 C4.76 13.96 7.48 14.45 9.79 13.58 L17.75 21.54 C18.78 22.57 20.44 22.57 21.46 21.54 C22.49 20.51 22.49 18.85 21.46 17.83 L13.54 9.9 C14.46 7.56 13.98 4.8 12.09 2.91 z" : transcription ?
            "M21 19 V5 C21 3.9 20.1 3 19 3 H5 C3.9 3 3 3.9 3 5 V19 C3 20.1 3.9 21 5 21 H19 C20.1 21 21 20.1 21 19 z M8.9 13.98 L11 16.51 L14.1 12.52 C14.3 12.26 14.7 12.26 14.9 12.53 L18.41 17.21 C18.66 17.54 18.42 18.01 18.01 18.01 H6.02 C5.6 18.01 5.37 17.53 5.63 17.2 L8.12 14 C8.31 13.74 8.69 13.73 8.9 13.98 z" : MainWindow.ThoughtGeometry);
        string state = segment.TryGetProperty("toolState", out var property) ? property.GetString() ?? "" : "";
        bool crossfade = tool && _state is not null && _state != state;
        string flat = summary.Replace('\n', ' ');
        if (!tool && !transcription && streaming)
        {
            var points = flat.EnumerateRunes().ToArray();
            if (points.Length > 60) flat = "\u2026" + string.Concat(points.TakeLast(60).Select(rune => rune.ToString()));
            var before = (_previous.StartsWith('\u2026') ? _previous[1..] : _previous).EnumerateRunes().ToArray();
            var after = (flat.StartsWith('\u2026') ? flat[1..] : flat).EnumerateRunes().ToArray();
            int overlap = Math.Min(before.Length, after.Length);
            while (overlap > 0 && !before.AsSpan(before.Length - overlap).SequenceEqual(after.AsSpan(0, overlap))) overlap--;
            _sourceStart += before.Length - overlap;
        }
        if (crossfade) _fade.Stop();
        _summary.Update(flat, crossfade);
        if (!crossfade && !_summary.IsTransitioning) _fade.Update(flat, streaming && (!tool || state is "calling" or "running"), reduced,
            _sourceStart - (!tool && flat.StartsWith('\u2026') ? 1 : 0));
        _summary.IsVisible = flat.Length > 0;
        _state = state; _previous = flat;
    }
}
