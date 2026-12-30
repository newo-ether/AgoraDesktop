using System.Text.Json;
using static Agora.Execution.WebBrowserJson;

namespace Agora.Execution;

internal sealed class WebBrowserTools(Func<string, OpenAiChatConfiguration, ChatToolGroup[]> readGroups,
    Func<string, string, bool, Task> toggleGroup)
{
    private long toolRevision;
    private (string Target, long Sequence, long Revision, ChatToolGroup[] Groups, HashSet<string> Enabled)? toolCatalog;

    private static object Frame(WebBrowserView view, ChatToolGroup[] groups, HashSet<string> enabled, long revision, bool failed,
        OpenAiChatConfiguration config)
    {
        List<object> items = [];
        if (!failed)
            foreach (var group in groups)
                items.Add(new
                {
                    id = group.Id, tokens = group.Tools.Sum(t => t.Tokens), unavailable = group.Unavailable,
                    tools = group.Tools.Select(t => new { name = t.Name, description = t.Description, tokens = t.Tokens }).ToArray()
                });
        return new
        {
            type = "session_tools", connectionId = view.Id, conversationId = view.ConversationId, seq = view.Sequence, revision, failed, groups = items,
            enabledGroups = failed ? Array.Empty<string>() : groups.Where(g => enabled.Contains(g.Id)).Select(g => g.Id).ToArray(),
            // Android SessionToolCatalog.build: the tool-use preamble the provider charges once
            // per request that carries tools. Group and tool figures exclude it.
            toolSetTokens = failed ? 0 : AnthropicEnvelope.ToolSetOverheadTokens(config.ApiModel)
        };
    }

    internal async Task<object?> ExecuteAsync(WebBrowserView view, JsonElement command, OpenAiChatConfiguration config)
    {
        long revision = Number(command, "revision");
        if (Text(command, "type") == "session_tool_toggle")
        {
            string? id = Text(command, "toolGroup");
            // WebUiSessionToolsController.toggle: a reply answers the catalog revision it edits,
            // and only a carried group may be switched.
            if (toolCatalog is not { } catalog || catalog.Target != view.Target || catalog.Sequence != view.Sequence ||
                catalog.Revision != revision || catalog.Revision != toolRevision ||
                catalog.Groups.FirstOrDefault(g => g.Id == id) is not { } group || group.Unavailable is not null)
                return null;
            bool enabled = Flag(command, "enabled");
            await toggleGroup(view.Target, group.Id, enabled);
            var next = new HashSet<string>(catalog.Enabled, StringComparer.Ordinal);
            if (enabled) next.Add(group.Id); else next.Remove(group.Id);
            toolCatalog = catalog with { Enabled = next };
            return Frame(view, catalog.Groups, next, revision, false, config);
        }
        if (revision <= toolRevision) return null;
        toolRevision = revision;
        ChatToolGroup[] groups = [];
        bool failed = false;
        try { groups = readGroups(view.Target, config); }
        catch (Exception e) when (e is not OperationCanceledException) { failed = true; }
        HashSet<string> enabledGroups = failed ? [] : groups.Where(g => g.CatalogEnabled).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        toolCatalog = failed ? null : (view.Target, view.Sequence, revision, groups, enabledGroups);
        return Frame(view, groups, enabledGroups, revision, failed, config);
    }
}
