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
    private MaterialPageFade? _detailPageFade;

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
        "tool" or "hosted_tool" => SearchOrToolTitle(segment),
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
        BeginDetailPageChange(animate);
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
            var button = new MaterialButton { Name = "DetailListItem", Content = layout, CornerRadius = corners, Padding = new Thickness(10), Margin = new Thickness(0, index == 0 ? 0 : 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.Bind(BackgroundProperty, this.GetResourceObservable("DetailRowFill"));
            button.Click += (_, e) =>
            {
                e.Handled = true;
                DetailBack.IsVisible = true;
                DetailTitle.Text = SegmentTitle(segment);
                BeginDetailPageChange(true);
                DetailScroll.Margin = new Thickness(24, 4, 24, 32);
                DetailScroll.Offset = default;
                RenderSegmentDetails(segment);
                CloseDetails.Focus();
            };
            DetailContent.Children.Add(button);
        }
        CloseDetails.Focus();
    }

    private void BeginDetailPageChange(bool animate)
    {
        _detailPageFade?.Finish();
        if (!animate || ReducedMotion || DetailContent.Children.Count == 0)
        {
            DetailContent.Children.Clear();
            return;
        }

        // Keep the outgoing viewport at its own scroll position while the next page starts at the top.
        var previous = new StackPanel { Spacing = DetailContent.Spacing, Width = DetailContent.Bounds.Width };
        var rows = DetailContent.Children.ToArray();
        DetailContent.Children.Clear();
        previous.Children.AddRange(rows);
        var layer = new Canvas { ClipToBounds = true, Margin = DetailScroll.Margin, Children = { previous } };
        Canvas.SetTop(previous, -DetailScroll.Offset.Y);
        var host = (Grid)DetailScroll.Parent!;
        Grid.SetRow(layer, Grid.GetRow(DetailScroll));
        host.Children.Insert(host.Children.IndexOf(DetailScroll), layer);
        _detailPageFade ??= new MaterialPageFade(this);
        _detailPageFade.Start(layer, DetailContent, () => host.Children.Remove(layer));
    }
}
