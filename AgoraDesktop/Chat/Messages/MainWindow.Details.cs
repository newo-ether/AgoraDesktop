using System;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _detailsExpanded;

    private void RenderSegmentDetails(JsonElement segment, bool streaming)
    {
        bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
        if (!tool)
        {
            if (DetailContent.Children.Count == 0)
            {
                var markdown = new MarkdownView(true);
                if (_segmentSheet is { Selected: int selected } sheet)
                    BindMarkdownMedia(markdown, sheet.Row, "segment:" + (sheet.Start + selected), 0);
                DetailContent.Children.Add(markdown);
            }
            ((MarkdownView)DetailContent.Children[0]).Update(StringValue(segment, "content"), streaming);
            return;
        }
        if (DetailContent.Children.Count == 0)
            DetailContent.Children.Add(new ToolDetailPanel(this) { Name = "ToolDetailPanel" });
        var panel = (ToolDetailPanel)DetailContent.Children[0];
        panel.Update(segment, Agora.Execution.ToolDetails.Project(segment, UiText.Language));
    }

    private void ShowSelectableText(string text)
    {
        BeginDetails(UiText.Get("Select Text"));
        var body = Body(text);
        body.FontSize = 14;
        DetailContent.Children.Add(body);
    }

    private bool _composerSettingsSheet;

    private void BeginDetails(string title, bool settings = false)
    {
        _pendingCitation = null;
        _composerSettingsSheet = settings;
        DetailLayout.RowDefinitions = new RowDefinitions(settings ? "48,0,*" : "28,57,*");
        DetailHeader.IsVisible = DetailRule.IsVisible = !settings;
        DetailHandleMark.Width = settings ? 32 : 36;
        DetailHandleMark.Height = settings ? 4 : 5;
        DetailHandleMark.Bind(BackgroundProperty, this.GetResourceObservable(settings ? "Muted" : "HandleInk"));
        DetailContent.Margin = default;
        _detailFocusReturn = FocusManager?.GetFocusedElement();
        _segmentSheet = null;
        _planSheet = null;
        DetailBack.IsVisible = false;
        _detailPageFade?.Finish();
        DetailContent.Opacity = 1; DetailContent.RenderTransform = null;
        DetailScroll.Margin = new Thickness(24, 4, 24, 32);
        _detailsExpanded = false; _detailClosing = false;
        _detailFraction = 0; _detailVelocity = 0;
        DetailStats.IsVisible = false; DetailTitle.FontSize = 22; DetailTitle.LineHeight = 28;
        DetailTitle.Text = title; DetailContent.Children.Clear(); DetailContent.Spacing = 0;
        DetailLayer.IsVisible = true; DetailSurface.IsHitTestVisible = true; DetailScroll.Offset = default;
        UpdateOverlayInput();
        DrawDetails(); AnimateDetails(.45);
        if (settings) DetailHandle.Focus(); else CloseDetails.Focus();
    }
    private void ResizeDetails()
    {
        if (DetailSurface is not null && DetailLayer.IsVisible) DrawDetails();
    }
    private void ToggleDetails(object? sender, RoutedEventArgs e)
    {
        if (_suppressDetailClick) { _suppressDetailClick = false; return; }
        if (_detailClosing) return;
        _detailsExpanded = !_detailsExpanded;
        AnimateDetails(_detailsExpanded ? .94 : .45);
    }
    private void DismissDetails(object? sender, PointerPressedEventArgs e) { HideDetails(); e.Handled = true; }
    private void CloseDetailsClick(object? sender, RoutedEventArgs e) => HideDetails();
    private void HideDetails()
    {
        if (!DetailLayer.IsVisible || _detailClosing) return;
        _detailPageFade?.Finish();
        _detailClosing = true; DetailSurface.IsHitTestVisible = false;
        DetailHandle.Focus();
        AnimateDetails(0);
    }
    private static SelectableTextBlock ThoughtText(string text) => new() { Text = text, Classes = { "body", "thoughtBody" } };
}
