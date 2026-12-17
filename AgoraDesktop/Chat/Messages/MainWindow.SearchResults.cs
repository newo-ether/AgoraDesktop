using System;
using System.Collections.Generic;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private string SearchOrToolTitle(JsonElement segment)
    {
        string name = StringValue(segment, "toolName");
        if (name == "mcp_call_tool")
        {
            var target = StringValue(segment, "toolTarget");
            var label = StringValue(segment, "toolDisplayName");
            if (target.Length != 0 && label.Length != 0) return target + "/" + label;
            if (StringValue(segment, "toolState") == "calling" &&
                _runtime.McpPresentation(StringValue(segment, "toolArgs")) is { } pending)
                return pending.Target + "/" + pending.Name;
        }
        return name switch
        {
            "mcp_list_servers" => UiText.Get("List MCP servers"),
            "mcp_search_tools" => UiText.Get("Search MCP tools"),
            "mcp_call_tool" => UiText.Get("Call MCP tool"),
            "openai_search" => UiText.Get("OpenAI Search"),
            "deepseek_search" => UiText.Get("DeepSeek Search"),
            "gemini_google_search" => UiText.Get("Google Search"),
            "web_search" => UiText.Get("Web Search"),
            "conversation_search" => UiText.Get("Search Conversations"),
            "conversation_list" => UiText.Get("List Conversations"),
            "conversation_read" => UiText.Get("Read Conversation"),
            _ => ToolDisplayName(name)
        };
    }

    private static IEnumerable<JsonElement> SearchRows(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) yield break;
        JsonElement rows;
        if (!root.TryGetProperty("results", out rows))
        {
            if (root.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object)
                action.TryGetProperty("sources", out rows);
            if (root.TryGetProperty("grounding", out var grounding) && grounding.ValueKind == JsonValueKind.Object)
                grounding.TryGetProperty("groundingChunks", out rows);
        }
        if (rows.ValueKind != JsonValueKind.Array) yield break;
        foreach (var row in rows.EnumerateArray())
            if (row.ValueKind == JsonValueKind.Object)
                yield return row.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object ? web : row;
    }

    private bool DisplaySearchResults(JsonElement segment, string result)
    {
        if (StringValue(segment, "toolName") is not ("web_search" or "deepseek_search" or "openai_search" or "gemini_google_search")) return false;
        try
        {
            using var json = JsonDocument.Parse(result);
            var list = new StackPanel { Margin = new Thickness(-8, 0) };
            foreach (var row in SearchRows(json.RootElement))
            {
                string url = StringValue(row, "url", StringValue(row, "uri"));
                string title = StringValue(row, "title");
                if (string.IsNullOrWhiteSpace(title)) title = url;
                string snippet = StringValue(row, "snippet", StringValue(row, "description", StringValue(row, "content")));
                if (title.Length == 0 && snippet.Length == 0) continue;
                if (list.Children.Count != 0)
                {
                    var rule = new Border { Height = 1, Opacity = .16, Margin = new Thickness(8, 0) };
                    rule.Bind(BackgroundProperty, this.GetResourceObservable("Muted"));
                    list.Children.Add(rule);
                }
                var labels = new StackPanel { Spacing = 5 };
                void Line(string text, int size, int height, string color, bool bold = false)
                {
                    if (text.Length == 0) return;
                    var label = new TextBlock { Text = text, FontSize = size, LineHeight = height, TextWrapping = TextWrapping.Wrap,
                        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal };
                    label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(color));
                    labels.Children.Add(label);
                }
                Line(title, 16, 22, "OnSurface", true);
                Line(snippet, 13, 18, "Muted");
                Line(url, 12, 16, "Primary");
                if (Agora.Execution.AnswerCitations.SafeUrl(url) is { } uri)
                {
                    var link = new Button
                    {
                        Name = "SearchResult", Content = labels, Classes = { "preview" }, Padding = new Thickness(8, 12),
                        CornerRadius = new CornerRadius(12), ClipToBounds = true, Background = Brushes.Transparent,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };
                    link.Click += async (_, _) =>
                    {
                        try { if (!await Launcher.LaunchUriAsync(uri)) Notice(url); }
                        catch (Exception e) { Notice(e.Message); }
                    };
                    list.Children.Add(link);
                }
                else list.Children.Add(new Border { Child = labels, Padding = new Thickness(8, 12) });
            }
            if (list.Children.Count == 0) return false;
            DetailContent.Children.Add(list);
            return true;
        }
        catch (JsonException) { return false; }
    }
}
