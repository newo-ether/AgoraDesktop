using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private const string HistoryGroup = "past_conversations";
    public bool AccessPastConversations => ReadSwitch("accessPastConversations", true);
    public int SearchMatchLimit => SettingInt(Settings.Read().Element, "searchMatchLimit", 10, 5, 30);
    public int SearchContextWindow => SettingInt(Settings.Read().Element, "searchContextWindow", 8, 4, 32);

    // Drawer search is a local user action, independent of permission to expose history to a model.
    public IReadOnlyList<HistoryHit> SearchDrawerMessages(string query, CancellationToken token) =>
        HistoryHits(query.Trim(), 20, new(), token);

    private IReadOnlyList<HistoryHit> HistoryHits(string query, int limit, HistoryFilter filter, CancellationToken token) =>
        Store.SearchHistory(query, limit, filter, payload =>
        {
            using var doc = JsonDocument.Parse(payload);
            return CitationSegments.Read(doc.RootElement).Any(c => c.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
        }, token);

    private bool CanReadHistory(string caller) => AccessPastConversations && !Store.IsAgent(caller) &&
        !DisabledGroups(ChatSettings(caller)).Contains(HistoryGroup);

    private IEnumerable<AgentTool> HistoryTools(string caller)
    {
        AgentTool Tool(string name, string description, string json, Func<JsonElement, CancellationToken, AgentToolResult> execute) =>
            new(name, description, new JsonObjectPayload(json), (args, token) => Task.Run(() =>
            {
                if (!CanReadHistory(caller)) return HistoryError(name, "access_denied");
                try
                {
                    var result = execute(args, token);
                    token.ThrowIfCancellationRequested();
                    return CanReadHistory(caller) ? result : HistoryError(name, "access_denied");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { return HistoryError(name, name["conversation_".Length..] + "_error"); }
            }, token));

        yield return Tool("conversation_search",
            "Search past top-level conversations (excluding subagents) to recall prior facts, decisions, or context.",
            """
            {"type":"object","properties":{
              "query":{"type":"string","description":"Search query."},
              "limit":{"type":"integer","description":"Maximum hits (1-30). Defaults to the user's setting."},
              "context_window":{"type":"integer","description":"Surrounding messages per hit (4-32)."},
              "conversation_id":{"type":"string","description":"Restrict to one conversation ID or 'current'."},
              "exclude_current":{"type":"boolean","description":"Exclude the current conversation (default false)."},
              "participant":{"type":"string","description":"Filter by 'user' or 'model'."},
              "after":{"type":"string","description":"ISO 8601 date or time, inclusive. Local time if no offset."},
              "before":{"type":"string","description":"ISO 8601 date or time, exclusive. Local time if no offset."}
            },"required":["query"]}
            """, (args, token) => SearchHistory(caller, args, token));
        yield return Tool("conversation_list",
            "List top-level conversations (excluding subagents) with IDs, titles, update times and current/generating flags.",
            """
            {"type":"object","properties":{
              "order":{"type":"string","description":"Sort by update time, asc or desc (default desc)."},
              "offset":{"type":"integer","description":"Conversations to skip (default 0)."},
              "limit":{"type":"integer","description":"Page size (1-50, default 20)."}
            },"required":[]}
            """, (args, _) => ListHistory(caller, args));
        yield return Tool("conversation_read",
            "Read the selected branch of a top-level conversation or a subagent owned by this conversation.",
            """
            {"type":"object","properties":{
              "conversation_id":{"type":"string","description":"Conversation ID or 'current'."},
              "offset":{"type":"integer","description":"Messages to skip (default 0)."},
              "after_message_id":{"type":"string","description":"Previous next_after_message_id cursor. Overrides offset."},
              "limit":{"type":"integer","description":"Page size (1-100, default 50)."}
            },"required":["conversation_id"]}
            """, (args, token) => ReadHistory(caller, args, token));
    }

    private static AgentToolResult HistoryError(string type, string error, string? query = null, string? id = null)
    {
        var result = new JsonObject { ["type"] = type, ["error"] = error };
        if (query is not null) result["query"] = query;
        if (id is not null) result["conversation_id"] = id;
        return new(result.ToJsonString(), true);
    }

    private static int HistoryInt(JsonElement args, string field, int fallback, int min, int max) =>
        args.TryGetProperty(field, out var raw) && int.TryParse(raw.ToString(), out int n) ? Math.Clamp(n, min, max) : fallback;

    private static string? HistoryText(JsonElement args, string field) =>
        args.TryGetProperty(field, out var raw) && raw.ValueKind == JsonValueKind.String &&
        raw.GetString()?.Trim() is { Length: > 0 } value ? value : null;

    private static string HistoryTime(long milliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static JsonObject HistoryRow(HistoryMessage message, bool includeError)
    {
        var row = new JsonObject
        {
            ["message_id"] = message.Id, ["participant"] = message.Role == StoredMessageRole.User ? "USER" : "MODEL",
            ["text"] = message.Text, ["status"] = message.Status == StoredMessageStatus.ToolCalling ? "TOOL_CALLING" :
                message.Status.ToString().ToUpperInvariant(), ["run_id"] = message.RunId,
            ["run_sequence"] = message.RunSequence, ["timestamp"] = HistoryTime(message.Timestamp)
        };
        if (includeError && message.Status == StoredMessageStatus.Error && message.Error is { } error)
        {
            row["error"] = error;
            if (message.ErrorCode != null) row["error_code"] = message.ErrorCode;
        }
        return row;
    }

    private AgentToolResult ListHistory(string caller, JsonElement args)
    {
        int offset = HistoryInt(args, "offset", 0, 0, int.MaxValue);
        int limit = HistoryInt(args, "limit", 20, 1, 50);
        var list = Store.ReadConversations().Where(c => SqliteConversationStore.AgentParent(c) is null).ToArray();
        if ("asc".Equals(HistoryText(args, "order"), StringComparison.OrdinalIgnoreCase)) Array.Reverse(list);
        var active = ReadGeneratingConversations();
        return new(JsonSerializer.Serialize(new
        {
            type = "conversation_list", current_conversation_id = caller, total = list.Length, offset, limit,
            has_more = (long)offset + limit < list.Length,
            conversations = list.Skip(offset).Take(limit).Select(c => new
            {
                id = c.Id, title = c.Title, is_generating = active.Contains(c.Id), is_current = c.Id == caller,
                timestamp = HistoryTime(c.LastUpdated)
            })
        }));
    }

    private AgentToolResult ReadHistory(string caller, JsonElement args, CancellationToken token)
    {
        const string type = "conversation_read";
        if (HistoryText(args, "conversation_id") is not { } id) return HistoryError(type, "missing_conversation_id");
        if (id.Equals("current", StringComparison.OrdinalIgnoreCase)) id = caller;
        int limit = HistoryInt(args, "limit", 50, 1, 100);
        int offset = HistoryInt(args, "offset", 0, 0, int.MaxValue);
        string? cursor = HistoryText(args, "after_message_id");
        string[] page = [];
        var branch = Store.ReadSelectedHistory(id, caller, token, ids =>
        {
            if (cursor is not null)
            {
                offset = 0;
                while (offset < ids.Count && ids[offset] != cursor) offset++;
                if (offset == ids.Count) { offset = -1; return []; }
                offset++;
            }
            return page = ids.Skip(offset).Take(limit).ToArray();
        });
        if (branch is null) return HistoryError(type, "not_found", id: id);
        if (offset < 0) return HistoryError(type, "cursor_not_found", id: id);
        bool more = offset + page.Length < branch.Total;
        return new(JsonSerializer.Serialize(new
        {
            type, conversation_id = id, title = branch.Title, total_messages = branch.Total, offset, limit, has_more = more,
            next_offset = more ? (int?)(offset + page.Length) : null, next_after_message_id = page.LastOrDefault() ?? cursor,
            messages = page.Select(key => HistoryRow(branch.Messages[key], true))
        }));
    }

    private static List<string[]> HistoryWindows(IReadOnlyList<string> ids, HashSet<string> matches, int surrounding, int remaining)
    {
        var ranges = new List<(int Start, int End)>();
        int half = surrounding / 2;
        for (int i = 0; i < ids.Count; i++)
        {
            if (!matches.Contains(ids[i])) continue;
            int start = Math.Max(0, Math.Min(i - half, ids.Count - 1 - 2 * half));
            int end = Math.Min(ids.Count, start + 2 * half + 1);
            if (ranges.Count > 0 && ranges[^1].End >= start)
            {
                if (end - ranges[^1].Start <= surrounding * 3)
                {
                    ranges[^1] = (ranges[^1].Start, end);
                    continue;
                }
                start = ranges[^1].End;
            }
            ranges.Add((start, end));
        }
        var windows = new List<string[]>();
        foreach (var (start, end) in ranges)
        {
            if (remaining == 0) break;
            var slice = ids.Skip(start).Take(Math.Min(remaining, end - start)).ToArray();
            if (!slice.Any(matches.Contains)) continue;
            windows.Add(slice);
            remaining -= slice.Length;
        }
        return windows;
    }

    private static bool ParseHistoryTime(string? text, long fallback, out long value)
    {
        value = fallback;
        if (text is null) return true;
        if (!DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date)) return false;
        value = date.ToUnixTimeMilliseconds();
        return true;
    }

    private AgentToolResult SearchHistory(string caller, JsonElement args, CancellationToken token)
    {
        const string type = "conversation_search";
        if (HistoryText(args, "query") is not { } query) return HistoryError(type, "no_query");
        AgentToolResult Fail(string code) => HistoryError(type, code, query);
        foreach (var key in new[] { "conversation_id", "participant", "after", "before" })
            if (args.TryGetProperty(key, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
                return Fail("invalid_" + key);
        bool exclude = false;
        if (args.TryGetProperty("exclude_current", out var flag) && !bool.TryParse(flag.ToString(), out exclude))
            return Fail("invalid_exclude_current");
        string? id = HistoryText(args, "conversation_id");
        if (id?.Equals("current", StringComparison.OrdinalIgnoreCase) == true) id = caller;
        string? participant = HistoryText(args, "participant")?.ToLowerInvariant();
        if (participant is not (null or "user" or "model" or "assistant")) return Fail("invalid_participant");
        StoredMessageRole? role = participant is null ? null : participant == "user" ? StoredMessageRole.User : StoredMessageRole.Model;
        if (!ParseHistoryTime(HistoryText(args, "after"), long.MinValue, out long after) ||
            !ParseHistoryTime(HistoryText(args, "before"), long.MaxValue, out long before)) return Fail("invalid_time");
        var filter = new HistoryFilter(id, exclude ? caller : null, role, after, before);
        var filters = new JsonObject();
        if (id is not null) filters["conversation_id"] = id;
        if (exclude) filters["exclude_conversation_id"] = caller;
        if (role is not null) filters["participant"] = role.ToString()!.ToUpperInvariant();
        static string Iso(long time) => DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFF'Z'", CultureInfo.InvariantCulture);
        if (after != long.MinValue) filters["after"] = Iso(after);
        if (before != long.MaxValue) filters["before"] = Iso(before);
        var hits = HistoryHits(query, HistoryInt(args, "limit", SearchMatchLimit, 1, 30), filter, token);
        int surrounding = HistoryInt(args, "context_window", SearchContextWindow, 4, 32);
        int remaining = 200;
        var results = new JsonArray();
        foreach (var group in hits.GroupBy(hit => hit.ConversationId))
        {
            if (remaining == 0) break;
            string conversation = group.Key;
            var matchIds = group.Select(h => h.MessageId).ToHashSet(StringComparer.Ordinal);
            List<string[]> windows = [];
            var branch = Store.ReadSelectedHistory(conversation, null, token, ids =>
            {
                windows = HistoryWindows(ids, matchIds, surrounding, remaining);
                return windows.SelectMany(window => window);
            });
            if (branch is null) continue;
            foreach (var slice in windows)
            {
                results.Add(new JsonObject
                {
                    ["title"] = branch.Title, ["conversation_id"] = conversation, ["top_score"] = 1,
                    ["match_count"] = slice.Count(matchIds.Contains),
                    ["messages"] = new JsonArray(slice.Select(key => (JsonNode)HistoryRow(branch.Messages[key], false)).ToArray())
                });
                remaining -= slice.Length;
            }
        }
        if (results.Count == 0) return Fail("no_results");
        var response = new JsonObject { ["type"] = type, ["query"] = query, ["count"] = results.Count, ["results"] = results };
        if (filters.Count > 0) response["filters"] = filters;
        return new(response.ToJsonString());
    }
}
