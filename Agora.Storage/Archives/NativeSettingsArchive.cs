using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed record NativeSettingsSnapshot(JsonObject Values, IReadOnlyList<string> Warnings);

// Only explicit portable fields enter the compatibility document. Applied fields are published to runtime settings.
public static class NativeSettingsArchive
{
    private static readonly HashSet<string> Booleans = Words("""
        visualizeContextRollout contextCompactEnabled contextCompactPreserveSystemPrompt codeExecutionEnabled googleSearchEnabled
        thinkingEnabled replayReasoningInHistory thinkingBudgetEnabled openAiServiceTierEnabled openAiResponsesApiEnabled anthropicCacheEnabled
        speechRecognitionEnabled textToSpeechEnabled titleGenerationEnabled titleGenerationNotificationsEnabled accessPastConversations accessSavedMemories accessActiveMemory
        accessSkills accessSkillsModify todoEnabled goalEnabled planAfterCompact subagentToolsEnabled subagentDeleteEnabled ragSearchEnabled webSearchEnabled imageGenEnabled autoCacheEnabled showUncachedNotification autoUpdateCheck
        imageTranscriptionEnabled shellEnabled shellConfirmEnabled askUserEnabled automationToolsEnabled exactExecutionEnabled
        automationWakeLockEnabled proxyEnabled showDocumentationFab amoledEnabled dynamicColor blurEffectsEnabled reduceMotion
        stickToBottom parseInlineDollarMath autoWrapCodeBlocks hapticsEnabled detailedTokenUsage autoExpandActiveGroup
        """);
    private static readonly HashSet<string> Strings = Words("""
        selectedModel contextCompactPrompt thinkingLevel openAiServiceTier anthropicCacheTtl titleGenerationPrompt
        modelSearchMethod manualSearchMethod appLanguage webSearchProvider webSearchBaseUrl imageGenSize imageTranscriptionPrompt
        speechRecognitionInputDevice proxyType proxyHost proxyPort proxyUsername proxyBypass themeMode colorScheme toolCallDisplayMode
        imageQualityMode subagentCapsuleDisplayMode thinkingSegmentDisplayMode schemeStyle fontPreference customFontName
        """);
    private static readonly HashSet<string> NullableStrings = Words("""
        textToSpeechActiveId speechRecognitionActiveId subagentRecommendedModel contextCompactModel titleGenerationModel activeRemoteEmbeddingModelId imageGenModel imageTranscriptionModel activeSystemPromptId
        """);
    private static readonly HashSet<string> Integers = Words("""
        codeBlockFontSizeSp contextTokenBudget contextCompactRetainCount contextCompactThresholdPercent thinkingBudgetTokens webSearchNumResults
        imageQualityMaxLongEdge imageQualityJpegQuality subagentMaxTotal subagentMaxConcurrent searchContextWindow searchMatchLimit imageTranscriptionBatchSize
        """);
    private static readonly HashSet<string> Numbers = Words("ragThreshold");
    private static readonly HashSet<string> NullableNumbers = Words("defaultTemperature defaultMaxTokens defaultTopP defaultFrequencyPenalty defaultPresencePenalty");
    private static readonly HashSet<string> Sets = Words("customModels enabledModels imageTranscriptionEnabledModels subagentEnabledModels");
    private static readonly HashSet<string> Maps = Words("modelAliases modelProviderNames modelContextWindows providerBaseUrls");
    private static readonly Dictionary<string, HashSet<string>> Records = new(StringComparer.Ordinal)
    {
        ["customProviders"] = Words("name protocol id legacyNames responsesApiEnabled anthropicCacheEnabled anthropicCacheTtl"),
        ["shellDevices"] = Words("id name description type serverUrl conchPublicKey sshHost sshPort sshUser sshHostKey"),
        ["mcpServers"] = Words("id name url transport enabled disabledTools"),
        ["speechRecognitionConfigs"] = Words("id name type protocol presetId baseUrl model language vocabulary preferOffline"),
        ["textToSpeechConfigs"] = Words("id name type protocol presetId baseUrl model language voice speed"),
        ["remoteEmbeddingModels"] = Words("id name type remoteModelName remoteBaseUrl batchSize")
    };
    private static readonly HashSet<string> Applied = Words("""
        modelContextWindows
        proxyEnabled proxyType proxyHost proxyPort proxyUsername proxyBypass
        accessPastConversations searchMatchLimit searchContextWindow
        speechRecognitionEnabled speechRecognitionConfigs speechRecognitionActiveId speechRecognitionInputDevice
        textToSpeechEnabled textToSpeechConfigs textToSpeechActiveId
        contextTokenBudget contextCompactEnabled contextCompactModel contextCompactPrompt
        contextCompactRetainCount contextCompactPreserveSystemPrompt contextCompactThresholdPercent
        imageQualityMode imageQualityMaxLongEdge imageQualityJpegQuality imageGenModel imageGenSize imageGenEnabled
        imageTranscriptionEnabled imageTranscriptionModel imageTranscriptionPrompt imageTranscriptionBatchSize imageTranscriptionEnabledModels
        webSearchEnabled webSearchProvider webSearchNumResults
        accessSkillsModify todoEnabled goalEnabled planAfterCompact subagentToolsEnabled subagentDeleteEnabled
        subagentMaxTotal subagentMaxConcurrent subagentCapsuleDisplayMode subagentEnabledModels subagentRecommendedModel
        accessSavedMemories accessActiveMemory accessSkills shellEnabled shellConfirmEnabled automationToolsEnabled askUserEnabled
        visualizeContextRollout blurEffectsEnabled reduceMotion toolCallDisplayMode thinkingSegmentDisplayMode autoExpandActiveGroup activeSystemPromptId
        themeMode showDocumentationFab amoledEnabled colorScheme schemeStyle stickToBottom autoWrapCodeBlocks codeBlockFontSizeSp parseInlineDollarMath
        defaultTemperature defaultMaxTokens defaultTopP defaultFrequencyPenalty defaultPresencePenalty
        thinkingEnabled replayReasoningInHistory thinkingLevel thinkingBudgetEnabled thinkingBudgetTokens openAiServiceTierEnabled openAiServiceTier
        """);
    private static readonly HashSet<string> ExecutionSwitches = Words("replayReasoningInHistory proxyEnabled accessPastConversations speechRecognitionEnabled textToSpeechEnabled shellEnabled automationToolsEnabled subagentToolsEnabled subagentDeleteEnabled imageTranscriptionEnabled imageGenEnabled");
    private static readonly HashSet<string> All = new(Booleans.Concat(Strings).Concat(NullableStrings).Concat(Integers)
        .Concat(Numbers).Concat(NullableNumbers).Concat(Sets).Concat(Maps).Concat(Records.Keys), StringComparer.Ordinal);

    public static NativeSettingsSnapshot Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Settings must be an object.");
        var result = new JsonObject(); var warnings = new List<string>();
        foreach (var field in value.EnumerateObject())
        {
            string name = field.Name == "maxContextWindow" ? "contextTokenBudget" : field.Name == "active_system_prompt_id" ? "activeSystemPromptId" : field.Name;
            if (!All.Contains(name)) { warnings.Add("Excluded non-portable Settings field: " + field.Name); continue; }
            if (result.ContainsKey(name)) throw new InvalidDataException("Duplicate portable Settings field: " + name);
            Validate(name, field.Value);
            if (Records.TryGetValue(name, out var allowed))
            {
                var records = new JsonArray(); var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in field.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Settings record: " + name);
                    if (name is "speechRecognitionConfigs" or "textToSpeechConfigs" &&
                        (!item.TryGetProperty("type", out var kind) || kind.GetString() is not ("SYSTEM" or "CLOUD")))
                    {
                        warnings.Add("Excluded non-portable voice profile: " + name);
                        continue;
                    }
                    var record = new JsonObject();
                    foreach (var property in item.EnumerateObject())
                    {
                        if (!allowed.Contains(property.Name)) { warnings.Add("Excluded non-portable " + name + " field: " + property.Name); continue; }
                        if (record.ContainsKey(property.Name)) throw new InvalidDataException("Duplicate Settings record field.");
                        ValidateRecordField(property.Name, property.Value);
                        record.Add(property.Name, JsonNode.Parse(property.Value.GetRawText()));
                    }
                    string? id = Text(record, "id");
                    if (string.IsNullOrWhiteSpace(id)) id = Text(record, "name");
                    if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) throw new InvalidDataException("Missing or duplicate Settings record identity: " + name);
                    if (name == "remoteEmbeddingModels" && Text(record, "type") != "REMOTE")
                        throw new InvalidDataException("Local Embedding records are not portable.");
                    ValidateCache(record);
                    records.Add(record);
                }
                result.Add(name, records);
            }
            else result.Add(name, JsonNode.Parse(field.Value.GetRawText()));
        }
        ValidateCache(result);
        return new(result, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    public static NativeSettingsSnapshot Capture(JsonObject settings)
    {
        var source = settings["portableSettings"]?.DeepClone() as JsonObject ?? new JsonObject();
        var suppressed = settings["portableSuppressedExecution"]?.AsArray().Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (string key in Applied)
            if (settings.ContainsKey(key) && !(suppressed.Contains(key) && source[key]?.GetValue<bool>() == true && settings[key]?.GetValue<bool>() == false))
                source[key] = settings[key]?.DeepClone();
        return Read(JsonSerializer.SerializeToElement(source));
    }

    public static NativeSettingsSnapshot Apply(JsonObject settings, NativeSettingsSnapshot imported, bool replace, Func<string?, string?> resolvePrompt)
    {
        var previous = Capture(settings).Values;
        var merged = replace ? new JsonObject() : (JsonObject)previous.DeepClone();
        var warnings = imported.Warnings.ToList();
        var suppressed = replace ? new HashSet<string>(StringComparer.Ordinal) : settings["portableSuppressedExecution"]?.AsArray()
            .Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        var incoming = (JsonObject)imported.Values.DeepClone();
        RemapProviders(previous, incoming, replace);
        foreach (var entry in incoming)
        {
            if (!replace && Sets.Contains(entry.Key) && merged[entry.Key] is JsonArray oldSet)
                merged[entry.Key] = new JsonArray(oldSet.Concat(entry.Value!.AsArray()).Select(node => node!.GetValue<string>())
                    .Distinct(StringComparer.Ordinal).Select(text => (JsonNode?)JsonValue.Create(text)).ToArray());
            else if (!replace && Maps.Contains(entry.Key) && merged[entry.Key] is JsonObject oldMap)
                foreach (var item in entry.Value!.AsObject()) oldMap[item.Key] = item.Value?.DeepClone();
            else if (!replace && Records.ContainsKey(entry.Key) && merged[entry.Key] is JsonArray oldRecords)
                merged[entry.Key] = MergeRecords(oldRecords, entry.Value!.AsArray());
            else merged[entry.Key] = entry.Value?.DeepClone();
        }
        // Replacing a configured endpoint must not silently redirect active audio or network traffic.
        if (imported.Values.Any(p => p.Key.StartsWith("proxy", StringComparison.Ordinal))) settings["proxyEnabled"] = false;
        if (imported.Values.ContainsKey("speechRecognitionConfigs") || imported.Values.ContainsKey("speechRecognitionActiveId"))
            settings["speechRecognitionEnabled"] = false;
        if (imported.Values.ContainsKey("textToSpeechConfigs") || imported.Values.ContainsKey("textToSpeechActiveId"))
            settings["textToSpeechEnabled"] = false;
        if (imported.Values.ContainsKey("activeSystemPromptId"))
            merged["activeSystemPromptId"] = resolvePrompt(Text(incoming, "activeSystemPromptId"));
        if (replace)
        {
            foreach (string key in Applied) settings.Remove(key);
            settings["localShellEnabled"] = false;
            foreach (string key in ExecutionSwitches) settings[key] = false;
        }
        foreach (string key in Applied)
        {
            if (!merged.ContainsKey(key) || !replace && !imported.Values.ContainsKey(key)) continue;
            if (ExecutionSwitches.Contains(key) && merged[key]?.GetValue<bool>() == true)
            {
                settings[key] = false; suppressed.Add(key);
                warnings.Add("Imported " + key + " retained for round trip but not enabled; enable it explicitly on this device.");
            }
            else
            {
                // Capture sanitizes records for export. A local merge must retain
                // unrelated device-only profiles and extensions in their original rows.
                settings[key] = !replace && key is ("speechRecognitionConfigs" or "textToSpeechConfigs") &&
                    settings[key] is JsonArray local
                    ? MergeRecords(local, incoming[key]!.AsArray(), localVoiceKey: key) : merged[key]?.DeepClone();
                suppressed.Remove(key);
            }
        }
        foreach (string key in imported.Values.Select(entry => entry.Key).Where(key => !Applied.Contains(key)))
            warnings.Add("Settings retained without activation on this desktop: " + key);
        settings["portableSuppressedExecution"] = new JsonArray(suppressed.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray());
        settings["portableSettings"] = merged;
        return new(merged, warnings.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static void RemapProviders(JsonObject previous, JsonObject incoming, bool replace)
    {
        if (incoming["customProviders"] is not JsonArray providers) return;
        var existing = replace ? [] : previous["customProviders"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var occupied = existing.Select(item => Text(item, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var models = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in providers.OfType<JsonObject>())
        {
            string name = Text(record, "name")?.Trim() ?? "";
            if (name.Length == 0 || !seen.Add(name) || Words("Google OpenAI Anthropic DeepSeek Qwen Groq Ollama Local").Any(reserved => reserved.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
                name.Equals("Open Router", StringComparison.OrdinalIgnoreCase) || name.Equals("OpenCode Go", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("OpenCode Account", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid or duplicate custom Provider name.");
            string? id = Text(record, "id");
            bool stable = id is not null && System.Text.RegularExpressions.Regex.IsMatch(id,
                "^custom-provider-[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string reference = stable ? id! : name;
            var match = existing.FirstOrDefault(item => stable && Text(item, "id") == id ||
                string.Equals(Text(item, "name"), name, StringComparison.OrdinalIgnoreCase));
            string target = match is not null ? Text(match, "id") ?? Text(match, "name")! : stable && !occupied.Contains(id!) ? id! : "custom-provider-" + Guid.NewGuid();
            var legacy = (record["legacyNames"]?.AsArray() ?? []).Concat(match?["legacyNames"]?.AsArray() ?? [])
                .Select(item => item!.GetValue<string>()).Append(reference).Where(text => text != target).Distinct(StringComparer.Ordinal).ToArray();
            string targetName = match is null ? name : Text(match, "name")!;
            record["id"] = target; record["name"] = targetName;
            record["legacyNames"] = new JsonArray(legacy.Select(text => (JsonNode?)JsonValue.Create(text)).ToArray());
            record["anthropicCacheEnabled"] ??= true; record["anthropicCacheTtl"] ??= "1h";
            occupied.Add(target); models[reference] = target; names[name] = targetName;
            foreach (string alias in legacy) models[alias] = target;
        }
        string Remap(string model)
        {
            var prefix = models.Keys.Where(key => key.Length > 0 && model.StartsWith(key + ":", StringComparison.Ordinal)).OrderByDescending(key => key.Length).FirstOrDefault();
            return prefix is null ? model : models[prefix] + model[prefix.Length..];
        }
        foreach (string key in new[] { "selectedModel", "contextCompactModel", "titleGenerationModel", "imageGenModel", "imageTranscriptionModel" })
            if (Text(incoming, key) is { } model) incoming[key] = Remap(model);
        foreach (string key in Sets)
            if (incoming[key] is JsonArray set) incoming[key] = new JsonArray(set.Select(item => (JsonNode?)JsonValue.Create(Remap(item!.GetValue<string>()))).ToArray());
        foreach (string key in Maps)
            if (incoming[key] is JsonObject map)
            {
                var remapped = new JsonObject();
                foreach (var item in map) remapped[key == "providerBaseUrls" ? names.GetValueOrDefault(item.Key, item.Key) : Remap(item.Key)] = item.Value?.DeepClone();
                incoming[key] = remapped;
            }
    }

    private static JsonArray MergeRecords(JsonArray existing, JsonArray imported, string? localVoiceKey = null)
    {
        var result = (JsonArray)existing.DeepClone();
        foreach (var raw in imported)
        {
            var record = raw!.AsObject(); string? id = Text(record, "id"); string? name = Text(record, "name");
            int index = Enumerable.Range(0, result.Count).FirstOrDefault(index =>
                id is not null && Text(result[index]!.AsObject(), "id") == id ||
                id is null && string.Equals(Text(result[index]!.AsObject(), "name"), name, StringComparison.OrdinalIgnoreCase), -1);
            if (index < 0) { result.Add(record.DeepClone()); continue; }
            var next = record.DeepClone().AsObject();
            var prior = result[index]!.AsObject();
            // Extensions belong to this local profile. An imported replacement
            // may reuse its ID while pointing to a different service.
            if (localVoiceKey != null && !string.IsNullOrWhiteSpace(id) &&
                Text(prior, "type") == Text(next, "type") && Text(prior, "protocol") == Text(next, "protocol") &&
                Text(prior, "baseUrl") == Text(next, "baseUrl"))
                foreach (var (field, value) in prior)
                    if (!Records[localVoiceKey].Contains(field)) next[field] = value?.DeepClone();
            result[index] = next;
        }
        return result;
    }

    private static void Validate(string name, JsonElement value)
    {
        bool valid = Booleans.Contains(name) ? value.ValueKind is JsonValueKind.True or JsonValueKind.False
            : Strings.Contains(name) ? value.ValueKind == JsonValueKind.String
            : NullableStrings.Contains(name) ? value.ValueKind is JsonValueKind.String or JsonValueKind.Null
            : Integers.Contains(name) ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)
            : Numbers.Contains(name) ? value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
            : NullableNumbers.Contains(name) ? value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double nullable) && double.IsFinite(nullable)
            : Maps.Contains(name) ? value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(item =>
                name == "modelContextWindows" ? !string.IsNullOrWhiteSpace(item.Name) &&
                    item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetInt32(out var tokens) && tokens is >= 128 and <= 100_000_000 :
                name == "modelProviderNames" ? item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False : item.Value.ValueKind == JsonValueKind.String)
            : value.ValueKind == JsonValueKind.Array && (!Sets.Contains(name) || value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String));
        if (!valid) throw new InvalidDataException("Invalid portable Settings field: " + name);
        if (NullableNumbers.Contains(name))
        {
            var parameter = new JsonObject { [char.ToLowerInvariant(name[7]) + name[8..]] = JsonNode.Parse(value.GetRawText()) };
            _ = GenerationParameters.Read(JsonSerializer.SerializeToElement(parameter));
        }
        if (name == "contextCompactThresholdPercent" && value.GetInt32() is < 50 or > 100 ||
            name == "contextCompactRetainCount" && value.GetInt32() < 0 ||
            name == "contextTokenBudget" && value.GetInt32() < 1)
            throw new InvalidDataException("Portable Settings value is out of range: " + name);
    }

    private static void ValidateRecordField(string name, JsonElement value)
    {
        bool valid = name is "legacyNames" or "disabledTools" ? value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
            : name is "speed" ? value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var speed) && double.IsFinite(speed)
            : name is "preferOffline" or "enabled" or "responsesApiEnabled" or "anthropicCacheEnabled" ? value.ValueKind is JsonValueKind.True or JsonValueKind.False
            : name is "sshPort" or "batchSize" ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)
            : value.ValueKind == JsonValueKind.String;
        if (!valid) throw new InvalidDataException("Invalid portable Settings record field: " + name);
    }

    private static void ValidateCache(JsonObject record)
    {
        if (record.TryGetPropertyValue("anthropicCacheEnabled", out var enabled) && (enabled is not JsonValue boolean || !boolean.TryGetValue<bool>(out _)) ||
            record.TryGetPropertyValue("anthropicCacheTtl", out var ttl) && (ttl is not JsonValue text || !text.TryGetValue<string>(out var duration) || duration is not ("5m" or "1h")))
            throw new InvalidDataException("Invalid Anthropic cache settings.");
    }

    private static string? Text(JsonObject value, string key) => value[key] is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
    private static HashSet<string> Words(string text) => new(text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
}
