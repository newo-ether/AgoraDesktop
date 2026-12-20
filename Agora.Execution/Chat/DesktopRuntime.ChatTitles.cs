using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public const string DefaultTitlePrompt =
        "You are a title generator. Output only a short title in the same language as the conversation.";
    public bool AutoGenerateTitle => ReadSwitch("titleGenerationEnabled", true);
    public bool TitleNotifications => ReadSwitch("titleGenerationNotificationsEnabled", false);

    public string? TitleModel => TitleSetting(Settings.Read().Element, "titleGenerationModel");
    public string TitlePrompt => TitleSetting(Settings.Read().Element, "titleGenerationPrompt") ?? DefaultTitlePrompt;

    private static string? TitleSetting(JsonElement settings, string key) =>
        settings.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(entry.GetString()) ? entry.GetString() : null;

    private static string Excerpt(string text, int limit)
    {
        var runes = text.EnumerateRunes().Take(limit + 1).ToArray();
        if (runes.Length <= limit) return text;
        return string.Concat(runes.Take(limit - 1)).TrimEnd() + "…";
    }

    internal static string InitialTitle(string text)
    {
        var title = Regex.Replace(text, @"\s+", " ").Trim();
        return title.Length == 0 ? "New Chat" : Excerpt(title, 32);
    }

    private static string TitleSource(StoredMessage message)
    {
        var row = message.Payload.Element;
        static string Field(JsonElement element, string field) =>
            element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
        var text = Field(row, "text");
        if (text.Length != 0 || Field(row, "attachmentMeta") is not { Length: > 0 } metadata) return text;
        using var document = JsonDocument.Parse(metadata);
        if (!document.RootElement.TryGetProperty("items", out var items)) return "";
        return string.Join("\n\n", items.EnumerateArray().Select(item =>
        {
            string label = Field(item, "file_name");
            if (label.Length == 0) label = Field(item, "type");
            if (Field(item, "text_content") is { Length: > 0 } content) return $"--- File: {label} ---\n{content}";
            if (Field(item, "transcription") is { Length: > 0 } transcript) return $"--- Image Transcription: {label} ---\n{transcript}";
            return $"--- Attachment: {label} ---\nType: {Field(item, "type")}";
        }));
    }

    public Task<bool> RenameChatAsync(StoredConversation conversation, string title, CancellationToken token = default,
        bool manual = true) =>
        Host.OpenConversation(conversation.Id).InvokeAsync(() => Store.TryUpdateTitle(conversation.Id, conversation.Title,
            title, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), manual), token);

    public Task<bool> ToggleChatPinAsync(string id, bool expected) =>
        Host.OpenConversation(id).InvokeAsync(() => Store.TryTogglePin(id, expected, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private readonly Dictionary<string, CancellationTokenSource> titleRequests = new(StringComparer.Ordinal);

    public async Task<bool> GenerateChatTitleAsync(string id, CancellationToken token, bool automatic = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (titleRequests)
        {
            if (titleRequests.TryGetValue(id, out var previous))
            {
                if (automatic) return false;
                _ = previous.CancelAsync();
            }
            titleRequests[id] = stop;
        }
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return await GenerateTitleCoreAsync(id, stop.Token, automatic).WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            lock (titleRequests)
                if (titleRequests.GetValueOrDefault(id) != stop) throw;
            throw new TimeoutException("Title generation timed out.");
        }
        finally
        {
            lock (titleRequests)
                if (titleRequests.GetValueOrDefault(id) == stop) titleRequests.Remove(id);
        }
    }

    private async Task<bool> GenerateTitleCoreAsync(string id, CancellationToken token, bool automatic)
    {
        var graph = await Host.OpenConversation(id).InvokeAsync(() => Store.ReadSnapshot(id), token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Conversation was deleted.");
        var path = SelectedMessages(graph).SkipWhile(row => row.Role != StoredMessageRole.User).ToArray();
        if (path.Length == 0) throw new InvalidOperationException("Conversation has no user message.");
        if (automatic && (!AutoGenerateTitle || graph.Conversation.Title != InitialTitle(
                path[0].Payload.Element.TryGetProperty("text", out var text) ? text.GetString() ?? "" : ""))) return false;
        string source = TitleSource(path[0]);
        var reply = path.Skip(1).FirstOrDefault(row => row.Role == StoredMessageRole.Model && row.Status == StoredMessageStatus.Success);
        if (automatic && reply is null) return false;
        if (reply is not null && TitleSource(reply) is { Length: > 0 } response)
            source = (source.Length == 0 ? "" : $"User: {source}\n\n") + "Assistant: " + Excerpt(response, 1200);
        if (source.Length == 0) throw new InvalidOperationException("Conversation has no usable text.");

        var settings = Settings.Read().Element;
        var config = ReadChatModels(TitleSetting(settings, "titleGenerationModel") ?? graph.Conversation.ModelId ?? reply?.ModelName).Configuration
            ?? throw new InvalidOperationException("Select an available title model.");
        var system = TitleSetting(settings, "titleGenerationPrompt") ?? DefaultTitlePrompt;
        var prompt = "Generate a short title (5 words maximum) for this conversation:\n\n" + source +
            "\n\nRespond with ONLY the title text, no quotes, no punctuation, no explanation.";
        var body = new JsonObject
        {
            ["model"] = config.ApiModel, ["stream"] = true,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = prompt })
        };
        config.ApplyGenerationControls(body, new DesktopThinkingOptions(Enabled: false), true);
        var request = new OpenAiChatRequest(config.Endpoint, config.CompilePayload(JsonSerializer.SerializeToElement(body)),
            config.BearerToken, config.Headers, protocol: config.Protocol);
        var output = new ProviderOutputAccumulator();
        await foreach (var item in MeteredClient().StreamAsync(request, token).ConfigureAwait(false))
        {
            output.Accept(item);
            if (output.Completed || output.Failure != null) break;
        }
        token.ThrowIfCancellationRequested();
        if (!output.Completed || output.Failure is not null || output.HasTools)
            throw new InvalidOperationException("Title generation failed.");
        string title = output.Snapshot().Element.GetProperty("text").GetString() ?? "";
        title = Regex.Split(title, @"</(?:think|thinking|reasoning|analysis|thought)>|<channel\|>", RegexOptions.IgnoreCase)[^1];
        title = Regex.Replace(title, @"<\|channel\|>final<\|message\|>|<\|[\w.-]+\|>|<turn\|>|</?s>", "");
        title = Regex.Replace(title, @"\s+", " ").Trim();
        if (title.Length == 0 || Regex.IsMatch(title, @"<(?:think|thinking|reasoning|analysis|thought)>", RegexOptions.IgnoreCase))
            throw new InvalidOperationException("The model returned an empty title.");
        return await RenameChatAsync(graph.Conversation, string.Concat(title.EnumerateRunes().Take(60)), token,
            manual: !automatic).ConfigureAwait(false);
    }
}
