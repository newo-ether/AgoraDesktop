using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class FiloComposerPatch(Func<JsonObject, DesktopThinkingOptions> chatThinking,
    Func<string, bool> promptAvailable, Func<bool> webEnabled, Func<bool> shellEnabled,
    Func<ChatToolGroup[]> readTools)
{
    // Parse and validate the entire change before storing anything. The only model
    // selection path is the ordinary model field, never a stale sheet's expectedModel.
    internal FiloControlChanges Parse(OpenAiChatConfiguration config, JsonElement command, bool draft,
        JsonObject? expectedSettings)
    {
        var current = draft ? new JsonObject() : expectedSettings ?? throw new InvalidOperationException();
        var thinking = chatThinking(current);
        var patch = FiloModelOptions.Read(config, thinking).Patch(command);
        if (!command.TryGetProperty("composer", out var change)) return new(patch);
        string? prompt = null;
        if (change.ValueKind != JsonValueKind.Object || !change.TryGetProperty("expectedModel", out var expected) ||
            expected.GetString() != config.Model) throw new InvalidOperationException("Selected model changed.");

        var controls = config.ControlsFor(thinking);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var groups = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var field in change.EnumerateObject())
        {
            if (!seen.Add(field.Name)) throw new InvalidDataException();
            var value = field.Value;
            switch (field.Name)
            {
                case "expectedModel": break;
                case "systemPromptId":
                    prompt = value.GetString() ?? throw new InvalidDataException();
                    if (prompt.Length != 0 && !promptAvailable(prompt))
                        throw new InvalidOperationException("System prompt is no longer available.");
                    break;
                case "budgetEnabled" when controls.Budget && !controls.RequiredBudget:
                    patch["thinkingBudgetEnabled"] = value.GetBoolean();
                    break;
                case "budgetTokens" when controls.Budget && DesktopThinkingOptions.BudgetPresets.Contains(value.GetInt32()):
                    patch["thinkingBudgetTokens"] = value.GetInt32();
                    break;
                case "codeExecution" when config.Protocol == ProviderProtocol.Gemini:
                    patch["codeExecutionEnabled"] = value.GetBoolean();
                    break;
                case "googleSearch" when config.Protocol == ProviderProtocol.Gemini:
                    patch["googleSearchEnabled"] = value.GetBoolean();
                    break;
                case "nativeSearch" when config.ResponsesApi || config.SupportsDeepSeekSearch:
                    patch["openAiWebSearchEnabled"] = value.GetBoolean();
                    break;
                case "webSearch" when webEnabled():
                    groups.Add("web", value.GetBoolean());
                    break;
                case "shell" when shellEnabled():
                    groups.Add("terminal", value.GetBoolean());
                    break;
                case "groups":
                    var available = readTools().Where(g => g.Unavailable == null)
                        .Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var group in value.EnumerateObject())
                    {
                        if (!ChatToolGroups.Independent(group.Name) || !available.Contains(group.Name))
                            throw new InvalidOperationException("Tool group unavailable.");
                        groups.Add(group.Name, group.Value.GetBoolean());
                    }
                    if (!value.EnumerateObject().Any()) throw new InvalidDataException();
                    break;
                case "parameters":
                    var keys = value.EnumerateObject().Select(item => item.Name).ToArray();
                    if (keys.Length != GenerationParameters.Fields.Length ||
                        !keys.ToHashSet(StringComparer.Ordinal).SetEquals(GenerationParameters.Fields))
                        throw new InvalidDataException();
                    var parameters = GenerationParameters.Read(value);
                    if (parameters.ContextWindow is < 4096 or > 1048576) throw new InvalidDataException();
                    foreach (var pair in parameters.ToJson()) patch[pair.Key] = pair.Value?.DeepClone();
                    break;
                default:
                    throw new InvalidOperationException("Unsupported conversation control.");
            }
        }
        if (groups.Count > 0)
            foreach (var pair in ChatToolGroups.Patch(current, groups)) patch[pair.Key] = pair.Value?.DeepClone();
        if (patch.Count == 0 && prompt == null) throw new InvalidDataException();
        if (config.SupportsDeepSeekSearch && patch["openAiWebSearchEnabled"]?.GetValue<bool>() == true)
        {
            var updated = current.DeepClone().AsObject();
            foreach (var pair in patch) updated[pair.Key] = pair.Value?.DeepClone();
            if (chatThinking(updated) is not { Enabled: true, Effort: not "none" })
                throw new InvalidOperationException("DeepSeek search requires thinking.");
        }
        return new(patch, prompt);
    }
}
