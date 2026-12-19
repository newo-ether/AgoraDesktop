using System.Text.Json;
using Presentation = Agora.Execution.ToolLabels.Presentation;

namespace Agora.Execution;

/// <summary>
/// Shared desktop / browser projection of WebUiToolDetail. No execution or file access belongs
/// here. Image indices refer to the original segment, even when an empty artifact is skipped.
/// </summary>
public static partial class ToolDetails
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { MaxDepth = 256 };

    public static JsonElement Project(JsonElement segment, string language, Func<string?, bool>? isAvailable = null)
        => Project(segment, ToolLabels.Resolve(segment), language, isAvailable);

    internal static JsonElement Project(JsonElement segment, Presentation p, string language, Func<string?, bool>? isAvailable)
    {
        var view = Text(segment, "remoteToolSource") is { } source
            ? Remote(p, source, language) ?? UnknownRemote(p, language)
            : Native(p, language);
        var images = ArrayItems(Field(segment, "toolImages")).Select((item, index) => (item, index))
            .Where(x => NonBlank(Text(x.item, "path")) != null || Flag(x.item, "unavailable"))
            .Select(x => new
            {
                x.index, width = Integer(x.item, "width"), height = Integer(x.item, "height"),
                unavailable = Flag(x.item, "unavailable") || isAvailable?.Invoke(Text(x.item, "path")) == false
            });
        return JsonSerializer.SerializeToElement(new
        {
            view.Kind,
            argumentsLabel = ToolStrings.Get(language, "arguments_label"),
            resultLabel = ToolStrings.Get(language, "result_label"),
            arguments = Document(view.Arguments, language),
            codeArgument = view.Code,
            view.Device,
            searchProvider = view.SearchProvider == null ? null :
                ToolStrings.Get(language, "tool_search_provider", view.SearchProvider),
            view.Body,
            images,
            squareCrop = p.Kind == "IMAGE_GENERATE",
            imageLabel = ToolStrings.Get(language, "tool_view_image"),
            imageFailedLabel = ToolStrings.Get(language, "attachment_copy_failed_image"),
            supplemental = view.Extra.Select(v => ToolDocuments.Project(v, language))
        }, Wire);
    }

    private sealed record DetailView(string Kind, object Body, string? Arguments, object? Code, List<string> Extra,
        string? Device = null, string? SearchProvider = null);

    private static DetailView Native(Presentation p, string language)
    {
        var device = NonBlank(p.Device);
        var args = p.Arguments;
        if (args.ValueKind != JsonValueKind.Object && p.Kind == "SHELL_EXECUTE" && p.RawArguments is { Length: <= 98304 })
            args = Parse(p.RawArguments);
        var body = Body(p, args, language);
        string? rawArguments = NonBlank(p.RawArguments);
        object? codeArgument = null;
        bool? number = p.Kind switch
        {
            "SHELL_EXECUTE" => false,
            "FILE_WRITE" or "MEMORY_CREATE" or "SKILL_CREATE" => true,
            "MEMORY_EDIT" or "SKILL_EDIT" when Option(args, "operation") == "replace" => true,
            "MEMORY_UPDATE_ACTIVE" => Option(args, "mode") switch
            {
                "append" or "prepend" => false, "replace" or null => true, _ => null
            },
            _ => null
        };
        var key = p.Kind == "SHELL_EXECUTE" ? "command" : "content";
        if (number.HasValue && Text(args, key) is { } code)
        {
            codeArgument = new { name = key, text = code, rows = number.Value ? Numbered(code) : null };
            rawArguments = Without(args, key);
        }
        else if (rawArguments == "{}" || body is EditBody) rawArguments = null;

        List<string> supplemental = p is { Kind: "MCP", State: "FAILED" }
            ? McpValues(p).Where(v => v != p.ErrorMessage).ToList()
            : [];
        return new(p.Kind, body, rawArguments, codeArgument, supplemental, device, NonBlank(p.Provider));
    }

    private static JsonElement? Document(string? value, string lang) =>
        value == null ? null : ToolDocuments.Project(value, lang);

    private static object Body(Presentation p, JsonElement args, string lang)
    {
        if (p.Kind is "SHELL_EXECUTE" or "SHELL_JOB_GET" or "SHELL_JOB_WAIT" or "SHELL_JOB_STOP")
            return Shell(p, args, lang);

        string Summary() => ToolLabels.Summary(p, lang);
        switch (p.State)
        {
            case "CALLING":
            case "RUNNING":
            case "BACKGROUND_RUNNING":
                return new
                {
                    type = "active", text = Summary(),
                    output = p.LiveOutput ?? (p.State == "CALLING" ? null : Text(p.Result, "output"))
                };
            case "FAILED":
                var claim = p.Name == "phone_claim" ? Text(p.Result, "error") switch
                {
                    "claim_denied" => ToolStrings.Get(lang, "phone_claim_denied"),
                    "claim_timeout" => ToolStrings.Get(lang, "tool_state_timeout"),
                    _ => null
                } : null;
                var reason = claim ?? p.ErrorMessage ??
                    (p.Kind == "FILE_TRANSFER" ? Summary() : ToolStrings.Get(lang, "tool_call_failed"));
                return new { type = "failed", text = reason, output = p.LiveOutput };
            case "TIMED_OUT":
                return new { type = "failed", text = Summary(), output = p.LiveOutput };
            case "STOPPED":
                return new { type = "stopped", text = ToolStrings.Get(lang, "tool_execution_stopped") };
        }

        switch (p.Kind)
        {
            case "FILE_GLOB":
                var paths = ArrayItems(Field(p.Result, "files")).Select(v =>
                    SplitPath(v.ToString(), Text(args, "path"))).ToArray();
                return paths.Length == 0 ? Muted(ToolStrings.Get(lang, "tool_found_no_files")) :
                    new { type = "paths", values = paths };
            case "FILE_GREP":
                if (p.Result.ValueKind != JsonValueKind.Object && NonBlank(p.RawResult) is { } clipped)
                    return Documents([clipped], lang);
                var groups = Grep(Field(p.Result, "matches"), args, lang);
                return groups.Length == 0 ? Muted(ToolStrings.Get(lang, "tool_found_no_matches")) :
                    new { type = "grep", groups };
            case "FILE_READ":
                return FileRead(p, lang);
            case "MEMORY_READ":
            case "SKILL_READ":
                if ((p.RawTextResult ?? p.RawResult) is { } markdown)
                {
                    var name = p.Name == "active_memory_read" ? null : p.Subject;
                    var lines = name != null || p.Name == "active_memory_read" ? Numbered(markdown) : null;
                    return FileBody(name, lines is { Length: > 0 } ? lines.Length : null, markdown, lines, null, lang, true);
                }
                break;
            case "FILE_EDIT":
            case "MEMORY_EDIT":
            case "SKILL_EDIT":
            case "MEMORY_UPDATE_ACTIVE":
                if (Edit(p, args, lang) is { } edit) return edit;
                break;
            case "WEB_SEARCH":
                return Search(p, lang);
            case "UNKNOWN" when p.Name == "code_execution" && Field(p.Result, "result") is { ValueKind: JsonValueKind.Object } executed:
                return Documents([JsonSerializer.Serialize(new
                {
                    type = "code_execution", outcome = Text(executed, "outcome"), output = Text(executed, "output")
                })], lang);
            case "MCP":
                var values = McpValues(p);
                if (values.Length != 0) return Documents(values, lang);
                break;
        }
        var raw = NonBlank(p.RawStructuredResult) ?? p.RawResult;
        return string.IsNullOrEmpty(raw) ? Muted(Summary()) : Documents([raw], lang);
    }

    private static string[] McpValues(Presentation p)
    {
        var parts = new[] { p.RawTextResult, p.RawStructuredResult }.Where(s => !string.IsNullOrWhiteSpace(s))
            .Cast<string>().ToArray();
        return parts.Length == 0 && NonBlank(p.RawResult) is { } raw ? [raw] : parts;
    }

    private static object Muted(string text) => new { type = "muted", text };
    private static object Documents(string[] parts, string lang) =>
        new { type = "documents", values = parts.Select(text => ToolDocuments.Project(text, lang)) };

    private static object Shell(Presentation p, JsonElement args, string lang)
    {
        var result = p.Result;
        var nested = Field(result, "result");
        var job = nested.ValueKind == JsonValueKind.Object ? nested : result;
        var fields = new Dictionary<string, string>();
        foreach (var key in new[] { "job_id", "description" })
        {
            var value = Text(job, key) ?? Text(result, key);
            if (!string.IsNullOrWhiteSpace(value) && value != Text(args, key)) fields[key] = value;
        }

        var output = NonBlank(Text(job, "output")) ?? NonBlank(string.Join('\n',
            new[] { Text(job, "stdout"), Text(job, "stderr") }.Where(v => !string.IsNullOrWhiteSpace(v))));
        if (output == null && NonBlank(p.LiveOutput) is { } live && live != "Starting durable background job" &&
            !live.StartsWith("Connecting to ", StringComparison.Ordinal)) output = live;
        if (output == null && p.State != "FAILED") output = ToolStrings.Get(lang, "tool_no_output");
        return new
        {
            type = "shell", status = ToolLabels.ShellExecutionSummary(p, lang),
            device = NonBlank(p.Device) ?? ToolStrings.Get(lang, "tool_unknown_device"),
            error = p.State == "FAILED" ? NonBlank(p.ErrorMessage) : null,
            output, metadata = Document(fields.Count == 0 ? null : JsonSerializer.Serialize(fields), lang)
        };
    }

    private static object Search(Presentation p, string lang)
    {
        var entries = Field(p.Result, "results");
        if (entries.ValueKind != JsonValueKind.Array) entries = Field(Field(p.Result, "action"), "sources");
        if (entries.ValueKind != JsonValueKind.Array) entries = Field(Field(p.Result, "grounding"), "groundingChunks");
        var results = ArrayItems(entries).Select((value, i) =>
        {
            var item = Field(value, "web") is { ValueKind: JsonValueKind.Object } web ? web : value;
            var url = Text(item, "url") ?? Text(item, "href") ?? Text(item, "uri");
            return new
            {
                title = Text(item, "title") ?? ToolStrings.Get(lang, "tool_web_result", i + 1),
                url, safeUrl = AnswerCitations.SafeUrl(url)?.OriginalString,
                snippet = Text(item, "snippet") ?? Text(item, "description") ?? Text(item, "content") ?? Text(item, "body")
            };
        }).ToArray();
        return results.Length == 0 ? Muted(ToolLabels.Summary(p, lang)) : new { type = "search", results };
    }

    private static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    private static string? Option(JsonElement element, string name) => NonBlank(Text(element, name))?.Trim().ToLowerInvariant();
    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool Flag(JsonElement element, string name) =>
        Field(element, name).ValueKind == JsonValueKind.True || Text(element, name) == "true";
    private static int? Integer(JsonElement element, string name) =>
        int.TryParse(Field(element, name).ToString(), out var n) ? n : null;
    private static IEnumerable<JsonElement> ArrayItems(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : [];
    private static JsonElement Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return default;
        try { return JsonSerializer.Deserialize<JsonElement>(raw); }
        catch (JsonException) { return default; }
    }

    private static string? Without(JsonElement args, params string[] properties)
    {
        var values = new Dictionary<string, JsonElement>();
        foreach (var field in args.EnumerateObject())
            if (!properties.Contains(field.Name)) values[field.Name] = field.Value;
        return values.Count == 0 ? null : JsonSerializer.Serialize(values);
    }
}
