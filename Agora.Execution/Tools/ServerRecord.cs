using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Only fields owned by this server participate in the precondition. Other
// servers and newer extension fields are retained from the live document.
internal sealed class ServerRecord
{
    private static readonly string[] SshFields =
        ["id", "name", "description", "enabled", "host", "port", "username", "hostKey", "credentialRef"];
    private static readonly string[] ConchFields = ["id", "name", "description", "enabled", "endpoint", "credentialRef"];
    private static readonly string[] McpFields =
        ["id", "name", "endpoint", "transport", "enabled", "requiresHeaders", "command", "workingDirectory",
         "arguments", "requiresEnvironment", "disabledTools"];
    private readonly JsonObject? value;
    private readonly string section;
    private readonly string id;
    private string[] Fields => section switch
    {
        "mcpServers" => McpFields,
        "conchServers" => ConchFields,
        "sshServers" => SshFields,
        _ => throw new ArgumentOutOfRangeException(nameof(section))
    };

    internal ServerRecord(string section, string id, JsonObject? row = null)
    {
        this.section = section;
        this.id = id;
        if (row == null) return;
        value = new JsonObject();
        foreach (var key in Fields)
            if (row.TryGetPropertyValue(key, out var field)) value[key] = field?.DeepClone();
    }

    internal ServerRecord(string section, string id, JsonElement row)
        : this(section, id, JsonNode.Parse(row.GetRawText())!.AsObject()) { }

    private JsonObject? Find(JsonObject document, string key) =>
        (document[key] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(item => item["id"]?.GetValue<string>() == id);

    private bool Matches(JsonObject? row) =>
        value == null ? row == null : row != null && Fields.All(key =>
            value.ContainsKey(key) == row.ContainsKey(key) && JsonNode.DeepEquals(value[key], row[key]));

    internal bool Current(JsonObject document) => Matches(Find(document, section));

    internal JsonObject? CheckedRow(JsonObject document, string target, bool deleting)
    {
        var row = Find(document, section);
        if (!Matches(row) || (target != section && Find(document, target) != null))
        {
            if (deleting) throw new SettingsDeletion.Changed();
            throw new InvalidOperationException("Failed to submit. Please try again.");
        }
        return row;
    }

    internal void Replace(JsonObject document, JsonObject? previous, string target, JsonObject? next)
    {
        int position = -1;
        if (previous != null)
        {
            var list = document[section]!.AsArray();
            if (section == "mcpServers") position = list.IndexOf(previous);
            list.Remove(previous);
            if (next != null)
                foreach (var (key, field) in previous)
                    if (!Fields.Contains(key) && !next.ContainsKey(key)) next[key] = field?.DeepClone();
        }
        if (next == null) return;
        if (document[target] is not JsonArray entries) document[target] = entries = [];
        if (position < 0) entries.Add(next);
        else entries.Insert(position, next);
    }
}
