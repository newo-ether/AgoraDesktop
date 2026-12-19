using System;
using System.Diagnostics;
using System.Linq;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private CitationRecord? _pendingCitation;

    private Control? AnswerActions(StoredMessage row)
    {
        var actions = MessageActions(row);
        if (actions is null) return null;
        var sources = CitationSegments.Read(row.Payload.Element);
        if (sources.Count == 0) return actions;
        var icon = SettingsControls.Glyph(RoundedIcons.Link, 18);
        icon.Bind(WebIcon.ForegroundProperty, icon.GetResourceObservable("CardInk"));
        string title = $"{sources.Count} {ToolStrings.Get(UiText.Language, "citation_sources")}";
        var summary = SourceButton(title, new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { icon, new TextBlock { Text = title, FontSize = 14, LineHeight = 20, FontWeight = FontWeight.SemiBold } }
        });
        summary.Name = "AnswerSources";
        summary.MinHeight = 36; summary.Margin = new Thickness(-4, 8, 0, 0);
        summary.Padding = new Thickness(16, 8);
        summary.Click += (_, _) => ShowSources(sources.ToArray());
        return new StackPanel { Children = { summary, actions } };
    }

    internal static Button SourceButton(string label, Control content)
    {
        var button = new MaterialButton
        {
            Content = content, CornerRadius = new CornerRadius(32), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = 0, MinHeight = 0
        };
        button.Bind(BackgroundProperty, button.GetResourceObservable("Tonal2"));
        button.Bind(ForegroundProperty, button.GetResourceObservable("CardInk"));
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal static void FadeSource(Control control)
    {
        control.Opacity = 0;
        control.AttachedToVisualTree += Begin;
        void Begin(object? sender, VisualTreeAttachmentEventArgs args)
        {
            control.AttachedToVisualTree -= Begin;
            if (TopLevel.GetTopLevel(control) is MainWindow { ReducedMotion: true }) { control.Opacity = 1; return; }
            var clock = Stopwatch.StartNew();
            FrameTimer? timer = null;
            timer = new FrameTimer(control, () =>
            {
                control.Opacity = Math.Min(1, clock.Elapsed.TotalMilliseconds / 320);
                if (control.Opacity >= 1) timer!.Stop();
            });
            control.DetachedFromVisualTree += (_, _) => { timer.Stop(); control.Opacity = 1; };
            timer.Start();
        }
    }

    private void OpenSources(CitationRecord[] sources)
    {
        if (sources.Length == 1) OpenCitation(sources[0]);
        else ShowSources(sources);
    }

    // Android AssistantMessageContent onSingleCitationActivate: open the safe URL, and keep the
    // source in front of the reader when the link cannot be opened.
    private async void OpenCitation(CitationRecord source)
    {
        if (CitationPolicy.SafeHttpUrl(source.Url) is not { } safe) { ShowSources([source]); return; }
        try
        {
            if (!await Launcher.LaunchUriAsync(new Uri(safe))) ShowSources([source]);
        }
        catch (Exception) { ShowSources([source]); }
    }

    private void ShowSources(CitationRecord[] sources)
    {
        string sourcesLabel = ToolStrings.Get(UiText.Language, "citation_sources");
        BeginDetails($"{sources.Length} {sourcesLabel}");
        int index = 0;
        foreach (var source in sources)
        {
            var number = new TextBlock
            {
                Text = (++index).ToString(), FontSize = 13, FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = .8
            };
            number.Bind(TextBlock.ForegroundProperty, number.GetResourceObservable("Muted"));
            var tint = new Border { CornerRadius = new CornerRadius(14), Opacity = .12 };
            tint.Bind(Border.BackgroundProperty, tint.GetResourceObservable("Muted"));
            var badge = new Grid { Width = 28, Height = 28, Children = { tint, number } };
            var title = new TextBlock { Text = source.Title, FontSize = 15, LineHeight = 20, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
            title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("OnSurface"));
            var labels = new StackPanel { Children = { title } };
            string metadata = string.Join(" - ", new[] { source.FileName, source.Location }
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
            if (metadata.Length > 0)
            {
                var detail = new TextBlock { Text = metadata, FontSize = 13, LineHeight = 18, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
                detail.Bind(TextBlock.ForegroundProperty, detail.GetResourceObservable("Muted"));
                labels.Children.Add(detail);
            }
            Grid.SetColumn(labels, 1);
            var button = new MaterialButton
            {
                Name = "CitationSource", Padding = new Thickness(14, 10),
                CornerRadius = new CornerRadius(32), ClipToBounds = true, Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*"), ColumnSpacing = 12, Children = { badge, labels } }
            };
            AutomationProperties.SetName(button,
                ToolStrings.Get(UiText.Language, "citation_source_accessibility", index, source.Title));
            button.Click += (_, _) => { _pendingCitation = source; HideDetails(); };
            FadeSource(badge);
            FadeSource(button);
            DetailContent.Children.Add(button);
        }
    }
}
