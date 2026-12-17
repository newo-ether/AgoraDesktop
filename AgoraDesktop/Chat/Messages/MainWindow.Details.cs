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
    private void ShowSegmentDetails(string title, JsonElement segment)
    {
        BeginDetails(title);
        RenderSegmentDetails(segment);
    }
    private void RenderSegmentDetails(JsonElement segment)
    {
        bool tool = StringValue(segment, "type") is "tool" or "hosted_tool";
        if (!tool) { var markdown = new MarkdownView(true); markdown.Update(StringValue(segment, "content")); DetailContent.Children.Add(markdown); return; }
        string state = StringValue(segment, "toolState");
        if (state is "failed" or "stopped")
        {
            var terminal = AnswerText(state == "stopped" ? "Stopped" : StringValue(segment, "toolResult", "Tool failed"));
            terminal.Bind(ForegroundProperty, this.GetResourceObservable("FaintInk")); DetailContent.Children.Add(terminal); return;
        }
        string arguments = StringValue(segment, "toolArgs");
        string result = StringValue(segment, "toolResult", StringValue(segment, "content"));
        if (arguments.Length != 0) AddDetailBlock("Arguments", arguments);
        if (result.Length != 0 && !DisplaySearchResults(segment, result)) AddDetailBlock("Result", result);
        if (ToolAttachments([segment], _pageDialog) is { } images) DetailContent.Children.Add(images);
    }
    private void AddDetailBlock(string label, string text)
    {
        var section = new StackPanel { Spacing = label == "Result" ? 6 : 5,
            Margin = new Thickness(0, 0, 0, label == "Arguments" ? 18 : 0) };
        var heading = new TextBlock { Text = label, FontSize = 12, LineHeight = 17, FontWeight = FontWeight.SemiBold };
        heading.Bind(ForegroundProperty, this.GetResourceObservable("Muted"));
        section.Children.Add(heading);
        string display = text;
        try { using var json = JsonDocument.Parse(text); display = JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true }); }
        catch (JsonException) { }
        var body = ThoughtText(display); body.FontFamily = new FontFamily("avares://AgoraDesktop/Assets/Fonts#JetBrains Mono");
        body.LineHeight = 19;
        section.Children.Add(body);
        DetailContent.Children.Add(section);
    }
    private void ShowTextDetails(string title, string text, bool plain = false)
    {
        BeginDetails(title);
        if (plain)
        {
            var body = Body(text); body.FontSize = 14; DetailContent.Children.Add(body);
        }
        else
        {
            var markdown = new MarkdownView(true); markdown.Update(text); DetailContent.Children.Add(markdown);
        }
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
        _detailGroup = null; _detailListFirst = false;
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
