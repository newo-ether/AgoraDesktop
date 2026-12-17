using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private JsonElement[]? _detailGroup;
    private string _detailGroupTitle = "";
    private bool _detailListFirst;
    private FrameTimer? _detailPageTimer;

    private void ShowGroupDetails(StoredMessage row, JsonElement selected)
    {
        BeginDetails(SegmentTitle(selected));
        var group = new List<JsonElement>();
        if (row.Payload.Element.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in segments.EnumerateArray())
            {
                if (StringValue(segment, "type") is "thought" or "tool" or "hosted_tool" or "transcription") group.Add(segment);
                else if (group.Any(item => item.GetRawText() == selected.GetRawText())) break;
                else group.Clear();
            }
        }
        _detailGroup = group.Any(item => item.GetRawText() == selected.GetRawText()) ? group.ToArray() : [selected];
        _detailGroupTitle = GroupTitle(row, _detailGroup, false).Title;
        _detailListFirst = false;
        DetailBack.IsVisible = false;
        RenderSegmentDetails(selected);
    }

    private string SegmentTitle(JsonElement segment) => StringValue(segment, "type") switch
    {
        "tool" or "hosted_tool" => ToolDisplayName(StringValue(segment, "toolName")),
        "transcription" => "Image transcription",
        _ => "Thinking"
    };

    private void DetailBackClick(object? sender, RoutedEventArgs e) { e.Handled = true; BackDetails(); }

    private void ShowGroupList(string title, JsonElement[] segments)
    {
        BeginDetails(title);
        _detailGroup = segments;
        _detailGroupTitle = title;
        _detailListFirst = true;
        RenderDetailList(false);
    }

    private bool BackDetails()
    {
        if (_detailGroup is null || !_detailListFirst || !DetailBack.IsVisible || _detailClosing) return false;
        RenderDetailList(true);
        return true;
    }

    private void RenderDetailList(bool animate)
    {
        if (_detailGroup is null) return;
        DetailBack.IsVisible = false;
        DetailTitle.Text = _detailGroupTitle;
        DetailContent.Children.Clear();
        DetailScroll.Margin = new Thickness(20, 8, 20, 24);
        DetailScroll.Offset = default;
        for (int index = 0; index < _detailGroup.Length; index++)
        {
            var segment = _detailGroup[index];
            bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
            var labels = new StackPanel();
            foreach (var (text, bold) in new[] { (SegmentTitle(segment), true),
                (tool ? ToolSummary(segment) : StringValue(segment, "content").Replace('\n', ' '), false) })
            {
                if (text.Length == 0) continue;
                var label = new TextBlock { Text = text, FontSize = 12, LineHeight = 17,
                    FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
                label.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
                labels.Children.Add(label);
            }
            var icon = ChatIcon(tool ? BuildGeometry : ThoughtGeometry, 16, tool ? 24 : 960);
            icon.Bind(ForegroundProperty, this.GetResourceObservable("Primary"));
            var arrow = ChatIcon(RightGeometry, 16);
            arrow.Bind(ForegroundProperty, this.GetResourceObservable("DisclosureInk"));
            var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("16,8,*,8,16"), Children = { icon } };
            Grid.SetColumn(labels, 2); layout.Children.Add(labels);
            Grid.SetColumn(arrow, 4); layout.Children.Add(arrow);
            var corners = _detailGroup.Length == 1 ? new CornerRadius(24) : index == 0 ? new CornerRadius(24, 24, 5, 5)
                : index == _detailGroup.Length - 1 ? new CornerRadius(5, 5, 24, 24) : new CornerRadius(5);
            var button = new Button { Name = "DetailListItem", Content = layout, Classes = { "preview" },
                CornerRadius = corners, Padding = new Thickness(10), Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.Bind(BackgroundProperty, this.GetResourceObservable("DetailRowFill"));
            button.Click += (_, e) =>
            {
                e.Handled = true;
                DetailBack.IsVisible = true;
                DetailTitle.Text = SegmentTitle(segment);
                DetailContent.Children.Clear();
                DetailScroll.Margin = new Thickness(24, 4, 24, 32);
                DetailScroll.Offset = default;
                RenderSegmentDetails(segment);
                AnimateDetailPage(false);
                CloseDetails.Focus();
            };
            DetailContent.Children.Add(button);
        }
        if (animate) AnimateDetailPage(true);
        CloseDetails.Focus();
    }

    private void AnimateDetailPage(bool list)
    {
        _detailPageTimer?.Stop();
        if (ReducedMotion)
        {
            DetailContent.Opacity = 1; DetailContent.RenderTransform = null; return;
        }
        var transform = new TranslateTransform();
        DetailContent.RenderTransform = transform;
        DetailContent.Opacity = 0;
        double from = Math.Max(0, DetailScroll.Bounds.Width) * (list ? -.33 : 1);
        var started = DateTime.UtcNow;
        var ease = MotionClock.Bezier(0, 0, .58, 1);
        _detailPageTimer = new FrameTimer(this, () =>
        {
            double elapsed = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / 240);
            double progress = ease.Ease(elapsed);
            DetailContent.Opacity = progress;
            transform.X = from * (1 - progress);
            if (elapsed >= 1) _detailPageTimer?.Stop();
        });
        transform.X = from;
        _detailPageTimer.Start();
    }
}
