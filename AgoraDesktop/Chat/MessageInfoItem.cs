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

public sealed class MessageInfoItem : MaterialButton
{

    internal const string ImageGeometry = "M21 19V5c0-1.1-.9-2-2-2H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2M8.9 13.98l2.1 2.53l3.1-3.99c.2-.26.6-.26.8.01l3.51 4.68a.5.5 0 0 1-.4.8H6.02c-.42 0-.65-.48-.39-.81L8.12 14c.19-.26.57-.27.78-.02";

    private static string ToolGeometry(JsonElement segment) => Agora.Execution.ToolLabels.Kind(segment) switch
    {
        "TODO_READ" or "TODO_UPDATE" => "M22 8c0-.55-.45-1-1-1h-7c-.55 0-1 .45-1 1s.45 1 1 1h7c.55 0 1-.45 1-1m-9 8c0 .55.45 1 1 1h7c.55 0 1-.45 1-1s-.45-1-1-1h-7c-.55 0-1 .45-1 1M10.47 4.63c.39.39.39 1.02 0 1.41l-4.23 4.25c-.39.39-1.02.39-1.42 0L2.7 8.16a.996.996 0 1 1 1.41-1.41l1.42 1.42l3.54-3.54c.38-.38 1.02-.38 1.4 0m.01 8.01c.39.39.39 1.02 0 1.41L6.25 18.3c-.39.39-1.02.39-1.42 0L2.7 16.16a.996.996 0 1 1 1.41-1.41l1.42 1.42l3.54-3.54c.38-.38 1.02-.38 1.41.01",
        "PHONE" => "M6 20V4V6v7v7ZM15.93 23Q15.28 23 14.7 22.74T13.7 22L8.65 15.95L9.78 14.8q.45-.45 1.1-.56q.65-.11 1.23.19L15 15.88V7h2q1.65 0 2.83 1.17T21 11v8q0 1.65-1.17 2.82T17 23H15.93ZM6 22Q5.18 22 4.59 21.41T4 20V4Q4 3.17 4.59 2.59T6 2h9q.83 0 1.41.59T17 4V7H15V4H6V20h6.03l1.68 2H6ZM11.21 6.71Q11.5 6.43 11.5 6T11.21 5.29T10.5 5Q10.08 5 9.79 5.29T9.5 6T9.79 6.71T10.5 7T11.21 6.71ZM15.93 21H17q.82 0 1.41-.57T19 19V11Q19 10.17 18.41 9.59T17 9V19.13L11.7 16.45l3.45 4.2q.15.18.35.26T15.93 21Z",
        var name when name.StartsWith("SUBAGENT_", StringComparison.Ordinal) => "M17 11h3a2 2 0 0 0 2-2V5a2 2 0 0 0-2-2h-3a2 2 0 0 0-2 2v1H9.01V5a2 2 0 0 0-2-2H4c-1.1 0-2 .9-2 2v4a2 2 0 0 0 2 2h3a2 2 0 0 0 2-2V8h2v7.01c0 1.65 1.34 2.99 2.99 2.99H15v1a2 2 0 0 0 2 2h3a2 2 0 0 0 2-2v-4a2 2 0 0 0-2-2h-3a2 2 0 0 0-2 2v1h-1.01c-.54 0-.99-.45-.99-.99V8h2v1c0 1.1.9 2 2 2",
        _ => MainWindow.BuildGeometry
    };

    private readonly TextBlock _title = new() { FontSize = 12, LineHeight = 17,
        FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly CrossfadeText _summary = new("", 12, 17, FontWeight.Normal);
    private readonly SummaryFade _fade;
    private readonly Grid _layout;
    private readonly MaterialIcon _icon = new() { Width = 16, Height = 16 };
    private readonly MaterialIcon _arrow = new() { Width = 16, Height = 16,
        Data = StreamGeometry.Parse("M9.29 6.71 C8.9 7.1 8.9 7.73 9.29 8.12 L13.17 12 L9.29 15.88 C8.9 16.27 8.9 16.9 9.29 17.29 C9.68 17.68 10.31 17.68 10.7 17.29 L15.29 12.7 C15.68 12.31 15.68 11.68 15.29 11.29 L10.7 6.7 C10.32 6.32 9.68 6.32 9.29 6.71 z") };
    private string? _state;
    private string _previous = "";
    private int _sourceStart;
    private JsonElement _segment;
    private StoredMessage _row = null!;
    private readonly Action<StoredMessage, JsonElement> _open;
    private bool? _compact;
    private CornerRadius _corners;
    private string? _geometrySource;
    private double _geometryViewport;

    public MessageInfoItem(Action<StoredMessage, JsonElement> open, bool sheet = false)
    {
        _open = open;
        _fade = new SummaryFade(_summary.Current);
        _title.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        _summary.Current.Bind(ForegroundProperty, this.GetResourceObservable(sheet ? "Muted" : "ActionInk"));
        _layout = new Grid { ColumnDefinitions = new ColumnDefinitions("0,0,*,0,0"),
            Children = { _icon, _arrow } };
        var labels = new StackPanel { Children = { _title, _summary } };
        Grid.SetColumn(labels, 2); Grid.SetColumn(_arrow, 4); _layout.Children.Add(labels);
        _icon.Bind(ForegroundProperty, this.GetResourceObservable(sheet ? "Primary" : "CardInk"));
        _arrow.Bind(ForegroundProperty, this.GetResourceObservable("DisclosureInk"));
        Content = _layout;
        _icon.IsVisible = _arrow.IsVisible = false;
        Padding = new Thickness(10, 8); CornerRadius = new CornerRadius(18);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        MinHeight = 0;
        Click += (_, e) => { e.Handled = true; _open(_row, _segment); };
    }

    public void SetCompact(bool compact, CornerRadius corners)
    {
        if (_compact == compact && _corners == corners) return;
        if (_compact != compact)
        {
            _compact = compact;
            Padding = compact ? new Thickness(10, 8) : new Thickness(10);
            _layout.ColumnDefinitions = new ColumnDefinitions(compact ? "0,0,*,0,0" : "16,8,*,8,16");
            _icon.IsVisible = _arrow.IsVisible = !compact;
        }
        _corners = corners;
        CornerRadius = corners;
    }

    public void Update(StoredMessage row, JsonElement segment, string title, string summary, bool tool, bool streaming, bool reduced)
    {
        _row = row; _segment = segment;
        Tag = row.Id;
        if (Name is null) Name = tool ? "ToolDetail" : "ThoughtDetail";
        _title.Text = title;
        bool transcription = segment.TryGetProperty("type", out var type) && type.GetString() == "transcription";
        double viewport = tool || transcription ? 24 : 960;
        if (_geometryViewport != viewport) _icon.Viewport = _geometryViewport = viewport;
        string geometry = tool ? ToolGeometry(segment) : transcription ? ImageGeometry : MainWindow.ThoughtGeometry;
        if (_geometrySource != geometry)
        {
            _geometrySource = geometry;
            _icon.Data = StreamGeometry.Parse(geometry);
        }
        string state = segment.TryGetProperty("toolState", out var property) ? property.GetString() ?? "" : "";
        bool crossfade = tool && _state is not null && _state != state;
        string flat = summary.Replace('\n', ' ');
        if (transcription && flat.Length == 0) flat = UiText.Get("Image transcription is empty.");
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
        _summary.Update(flat, crossfade && !reduced);
        if (!crossfade && !_summary.IsTransitioning) _fade.Update(flat, streaming && (!tool || state is "calling" or "running"), reduced,
            _sourceStart - (!tool && flat.StartsWith('\u2026') ? 1 : 0));
        _summary.IsVisible = flat.Length > 0;
        _state = state; _previous = flat;
    }
}
