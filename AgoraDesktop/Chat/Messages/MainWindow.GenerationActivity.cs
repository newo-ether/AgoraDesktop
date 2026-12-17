using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Agora.Storage;
using Avalonia;
using Avalonia.Controls;

namespace AgoraDesktop;

public partial class MainWindow
{
    private readonly Dictionary<string, (string Label, WebRetryActivity View)> _retryActivities = new();

    private void AddGenerationActivity(StackPanel content, StoredMessage row, List<JsonElement> blocks)
    {
        var payload = row.Payload.Element;
        bool live = row.Status is StoredMessageStatus.Transcribing or StoredMessageStatus.Sending or StoredMessageStatus.Thinking or StoredMessageStatus.ToolCalling;
        bool answer = blocks.Any(segment => StringValue(segment, "type") == "answer" &&
            !string.IsNullOrWhiteSpace(StringValue(segment, "content")));
        bool info = blocks.Any(segment => IsInfoSegment(segment) &&
            (StringValue(segment, "type") != "thought" || !string.IsNullOrWhiteSpace(StringValue(segment, "content"))));
        bool afterCard = content.Children.LastOrDefault() is WebInfoGroup or WebSegmentAppearance;
        if (row.Status is StoredMessageStatus.Stopped or StoredMessageStatus.Error || !string.IsNullOrWhiteSpace(StringValue(payload, "statusDetail")))
        {
            bool stopped = row.Status == StoredMessageStatus.Stopped;
            var terminal = AnswerText(stopped ? "Generation stopped" : StringValue(payload, "statusDetail", "Generation failed"));
            terminal.LineHeight = 24;
            terminal.Margin = new Thickness(0, afterCard ? 12 : 8, 0, 0);
            terminal.IsHitTestVisible = !stopped;
            terminal.Bind(ForegroundProperty, this.GetResourceObservable("FaintInk"));
            content.Children.Add(terminal);
        }
        else if (live && payload.TryGetProperty("retryAttempt", out var retry) && retry.TryGetInt32(out int attempt) && attempt > 0)
        {
            string label = "Retrying " + attempt + "/5...";
            if (!_retryActivities.TryGetValue(row.Id, out var cached) || cached.Label != label)
            {
                cached = (label, new WebRetryActivity(label, ReducedMotion));
                _retryActivities[row.Id] = cached;
            }
            if (cached.View.Parent is Panel parent) parent.Children.Remove(cached.View);
            cached.View.Margin = new Thickness(0, afterCard ? 12 : 0, 0, 0);
            content.Children.Add(cached.View);
        }
        else if (live && !answer && !info)
            content.Children.Add(new Grid { Name = "GenerationInlineSlot", Height = 24, Children = { new GenerationDot(ReducedMotion) } });
    }
}
