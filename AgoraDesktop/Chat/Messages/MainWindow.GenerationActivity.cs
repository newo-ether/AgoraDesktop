using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, (string Label, WebRetryActivity View)> _retryActivities = new();

    // Android AssistantMessageContent: the inline activity slot (retry or breathing dot, or the
    // inline terminal line when there is no answer), the answer error bar and the stopped bar.
    // All three read the shared MessagePresentation so the native surface and the WebUI agree.
    private void AddGenerationActivity(List<Control> content, StoredMessage row, List<JsonElement> blocks, StackPanel mounted)
    {
        string language = UiText.Language;
        var display = _runtime.Settings.Read().Element;
        string mode = MessagePresentation.NormalizeToolCallDisplayMode(StringValue(display, "toolCallDisplayMode"));
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
        var presented = _graph is null ? row : DesktopRuntime.ResolveDisplayMessage(_graph, row);
        var presentation = MessagePresentation.Content(presented, live, mode,
            StringValue(display, "thinkingSegmentDisplayMode"), ToolStrings.Get(language, "failed_to_generate"));
        string? retryText = MessagePresentation.RetryText(row, language);
        bool stopping = _composerSends.IsStopping(_conversationId);
        var inline = MessagePresentation.InlineActivityPresentation(presentation, stopping, retryText);
        string? terminal = presentation.InlineTerminalText(row, live, ToolStrings.Get(language, "generation_stopped"));
        bool precededByCard = presentation.TerminalImmediatelyFollowsCard(presentation.AnswerBodyText ?? "");
        if (row.Role == StoredMessageRole.Model &&
            (inline.Mode != AssistantInlineActivityMode.None || inline.RetainLayout || terminal != null))
        {
            double top = precededByCard ? 12 : 0;
            var retained = terminal == null && retryText == null
                ? mounted.Children.OfType<Grid>().FirstOrDefault(g => g.Name == "GenerationInlineSlot" &&
                    g.Children.Count == 1 && g.Children[0] is GenerationDot && g.Margin.Top == top)
                : null;
            var slot = retained ?? InlineActivitySlot(row, presentation, inline, stopping, retryText, terminal, language, top);
            // Compose draws the slot after the timeline block and before the compact answer body.
            bool sheet = mode != "timeline" && StringValue(display, "thinkingSegmentDisplayMode") == "bottom_sheet";
            bool compactBody = sheet && !blocks.Any(ToolCards.IsImage);
            if (compactBody && content.Count > 0 && content[^1] is MarkdownView)
                content.Insert(content.Count - 1, slot);
            else content.Add(slot);
        }
        if (presentation.ShowsErrorBar)
            content.Add(ErrorBar(presentation.ErrorContent!.ErrorText, language, precededByCard ? 12 : 8));
        else if (presentation.ShowsStoppedBar(row, live))
            content.Add(StoppedBar(ToolStrings.Get(language, "generation_stopped"), precededByCard ? 12 : 8));
    }

    private Control InlineActivitySlot(StoredMessage row, AssistantContentPresentation presentation,
        AssistantInlineActivityPresentation inline, bool stopping, string? retryText, string? terminal,
        string language, double top)
    {
        var slot = new Grid { Name = "GenerationInlineSlot", MinHeight = 24, Margin = new Thickness(0, top, 0, 0) };
        if (terminal != null)
        {
            if (presentation.ErrorContent != null)
                slot.Children.Add(ErrorBar(presentation.ErrorContent.ErrorText, language, 0));
            else slot.Children.Add(TerminalText(terminal, false, false));
            return slot;
        }
        // While stopping, Compose drops the owned mode but keeps the previously retained activity
        // in the layout, so the same dot or retry line stays visible until the stop settles.
        var owned = MessagePresentation.InlineActivityMode(presentation.GenerationActive,
            presentation.HasAnswerContent, presentation.MergedSegments.Any(MessagePresentation.IsInfoSegment), retryText);
        var visible = stopping ? owned : inline.Mode;
        if (visible == AssistantInlineActivityMode.Retry && retryText is not null)
        {
            string label = retryText + "...";
            if (!_retryActivities.TryGetValue(row.Id, out var cached) || cached.Label != label)
            {
                cached = (label, new WebRetryActivity(label, ReducedMotion));
                _retryActivities[row.Id] = cached;
            }
            if (cached.View.Parent is Panel previous) previous.Children.Remove(cached.View);
            slot.Children.Add(cached.View);
        }
        else slot.Children.Add(new GenerationDot(ReducedMotion));
        return slot;
    }

    // GenerationTerminalText: ChatType.body at onSurfaceVariant 55%, 24dp minimum height.
    private Control TerminalText(string text, bool selectable, bool fillWidth)
    {
        Control body = selectable
            ? new SelectableTextBlock { Text = text, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap, Classes = { "body" } }
            : new TextBlock { Text = text, FontSize = 16, LineHeight = 24, TextWrapping = TextWrapping.Wrap };
        body.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("FaintInk"));
        return new Grid { MinHeight = 24, HorizontalAlignment = fillWidth ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            Children = { body } };
    }

    // GenerationErrorBar: fillMaxWidth, padding(top, bottom 4), normalized selectable text.
    // Compose adds a Local help action only for Local: models; the desktop has no local provider.
    private Control ErrorBar(string errorText, string language, double top)
    {
        var column = new StackPanel { Name = "GenerationErrorBar", HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, top, 0, 4) };
        column.Children.Add(TerminalText(GenerationErrorText.Normalize(language, errorText), true, true));
        return column;
    }

    private Control StoppedBar(string text, double top)
    {
        var bar = TerminalText(text, false, false);
        bar.Margin = new Thickness(0, top, 0, 0);
        return bar;
    }
}
