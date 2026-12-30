using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class SubagentPolicy(DesktopSettingsStore settings, ModelCatalogOperations catalog, Func<string, bool> groupEnabled)
{
    internal bool Allowed(string id) => SubagentsEnabled && groupEnabled(id);
    internal OpenAiChatConfiguration? Model(string id) => catalog.ReadChatModels(id).Configuration;

    private JsonObject ReadRoot() => JsonNode.Parse(settings.Read().Json)!.AsObject();
    private bool Enabled(string key) => settings.Read().Element.TryGetProperty(key, out var value) && value.GetBoolean();

    internal bool SubagentsEnabled => Enabled("subagentToolsEnabled");
    internal bool SubagentDeletionEnabled => Enabled("subagentDeleteEnabled");
    internal int SubagentTotal => GenerationPreferences.SettingInt(settings.Read().Element, "subagentMaxTotal", 16, 1, 16);
    internal int SubagentConcurrent => AgentLimitSettings.Limits(settings.Read().Element).Concurrent;
    internal bool GroupSubagents => ProviderCatalogJson.Text(ReadRoot(), "subagentCapsuleDisplayMode") != "individual";
    internal string? RecommendedAgentModel => ProviderCatalogJson.Text(ReadRoot(), "subagentRecommendedModel");

    internal string[] AgentModels()
    {
        var selected = (ReadRoot()["subagentEnabledModels"] as JsonArray)?.OfType<JsonValue>()
            .Select(node => node.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (selected is not { Count: > 0 }) return [];
        return catalog.ReadChatModels(null).Choices.Select(m => m.Reference.Prefixed).Where(selected.Contains).Distinct().ToArray();
    }
}
