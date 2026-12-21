using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public static class InstructionTools
{
    public static IEnumerable<AgentTool> Saved(InstructionFileStore store, string kind, Func<bool> enabled, Func<bool>? modify = null)
    {
        foreach (var action in new[] { "list", "read", "create", "edit", "delete" })
        {
            bool reading = action is "list" or "read";
            bool permit() => enabled() && (reading || modify is null || modify());
            if (!permit()) continue;
            var name = kind + "_" + action;
            var properties = new Dictionary<string, object>();
            if (action != "list") properties["name"] = new { type = "string" };
            if (action == "read") properties["names"] = new { type = "array", items = new { type = "string" } };
            if (action is "create" or "edit")
            {
                properties["content"] = new { type = "string" };
                properties["description"] = new { type = "string" };
            }
            if (action == "edit")
            {
                properties["operation"] = new { type = "string", @enum = new[] { "replace", "patch", "rename", "describe" } };
                foreach (var key in new[] { "old_string", "new_string", "new_name" }) properties[key] = new { type = "string" };
            }
            string[] required = action switch
            {
                "create" => ["name", "content"], "edit" => ["name", "operation"], "delete" => ["name"], _ => []
            };
            string description = action switch
            {
                "list" => $"List saved {kind} file names and descriptions.",
                "read" => $"Read saved {kind} Markdown files by name or names.",
                "edit" => $"Edit one saved {kind} file. Provide content for replace, old_string and new_string for a unique patch, new_name for rename or description for describe.",
                _ => $"{action} a saved {kind} Markdown file."
            };
            if (kind == "skill")
            {
                description = action switch
                {
                    "list" => "List saved skill files with their names and compact descriptions.",
                    "read" => "Read one or more saved skill files. Read a relevant skill before applying it.",
                    "create" => "Create a saved Markdown skill file.",
                    "edit" => "Edit one aspect of a saved skill file. operation must be replace, patch, rename, or describe.",
                    _ => "Delete a saved skill file."
                };
                if (action is "create" or "edit")
                {
                    properties["content"] = new { type = "string", description = action == "create"
                        ? "The complete Markdown instructions." : "Complete replacement content for replace. May be empty." };
                    properties["description"] = new { type = "string", description = action == "create"
                        ? "A compact catalog description." : "New catalog description for describe. May be empty to remove it." };
                }
                if (action == "edit")
                {
                    properties["old_string"] = new { type = "string", description = "Exact non-empty unique text to replace for patch." };
                    properties["new_string"] = new { type = "string", description = "Replacement text for patch. May be empty to delete the match." };
                    properties["new_name"] = new { type = "string", description = "The target file name for rename." };
                }
            }
            yield return new AgentTool(name, description,
                new JsonObjectPayload(JsonSerializer.Serialize(new { type = "object", properties, required })), (args, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!permit()) return Task.FromResult(new AgentToolResult(kind == "skill"
                        ? reading ? "Error: Skill read access is disabled." : "Error: Skill modify access is disabled."
                        : "Instruction access is disabled.", true));
                    return Task.FromResult(ExecuteSaved(store, kind, action, args));
                });
        }
    }

    private static AgentToolResult ExecuteSaved(InstructionFileStore store, string kind, string action, JsonElement args)
    {
        static AgentToolResult Error(string message) => new("Error: " + message, true);
        string? Field(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (action == "list")
            return new(JsonSerializer.Serialize(new
            {
                type = kind + "_list", files = store.AvailableFiles().Select(item => new { name = item.Name, description = item.Description })
            }));
        if (action == "read" && args.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
        {
            var files = names.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(item => !string.IsNullOrWhiteSpace(item)).ToArray();
            if (files.Any(file => !store.Available(file))) return Error("Review the library conflict first.");
            if (files.Length > 0)
                return new(string.Join("\n\n", files.Select(file => $"--- {file} ---\n{store.Read(file)}")));
        }
        string? fileName = Field("name");
        if (string.IsNullOrWhiteSpace(fileName))
            return Error(action == "read" ? "Provide name or names." : "Provide a file name.");
        string normalized = InstructionFileStore.NormalizeName(fileName);
        if (!store.Available(normalized) || Field("new_name") is { Length: > 0 } rename && !store.Available(rename))
            return Error("Review the library conflict first.");
        string? content = Field("content"), description = Field("description");
        switch (action)
        {
            case "read": return new(store.Read(normalized));
            case "create":
                if (content is null) return Error("create requires content.");
                store.Create(normalized, content, description ?? "");
                return new(kind == "skill" ? $"Created {normalized}" : "File created.");
            case "edit":
                string? operation = Field("operation")?.Trim().ToLowerInvariant();
                string? oldText = Field("old_string"), newText = Field("new_string"), target = Field("new_name");
                switch (operation)
                {
                    case "replace":
                        if (content is null) return Error("replace requires content. Retry with the complete replacement text. An explicit empty string clears the file.");
                        break;
                    case "patch":
                        if (string.IsNullOrEmpty(oldText)) return Error("patch requires a non-empty old_string.");
                        if (newText is null)
                            return Error("patch requires new_string. " + (content is null ? "" : "Only replace uses content. ") +
                                "An explicit empty string deletes the matched text.");
                        break;
                    case "rename":
                        if (string.IsNullOrWhiteSpace(target)) return Error("rename requires a non-blank new_name.");
                        break;
                    case "describe":
                        if (description is null) return Error("describe requires description. An explicit empty string removes it.");
                        break;
                    default: return Error("operation must be replace, patch, rename, or describe.");
                }
                bool changed = store.Edit(normalized, operation, content, oldText, newText, target, description);
                if (kind != "skill") return new("File updated.");
                if (!changed) return new("No changes made.");
                return new("Updated " + (operation == "rename" ? InstructionFileStore.NormalizeName(target!) : normalized));
            case "delete":
                store.Delete(normalized);
                return new(kind == "skill" ? $"Deleted {normalized}" : "File deleted.");
            default: throw new ArgumentException("Unknown instruction action.");
        }
    }

    public static IEnumerable<AgentTool> Active(InstructionFileStore store, Func<bool> enabled)
    {
        string Read() { try { return store.Read("active_memory.md"); } catch (FileNotFoundException) { return ""; } catch (DirectoryNotFoundException) { return ""; } }
        yield return new AgentTool("active_memory_read", "Read the current stored active memory.", JsonObjectPayload.Empty,
            (_, _) => Task.FromResult(enabled() && store.BlockedNames.Count == 0 ? new AgentToolResult(Read()) : new AgentToolResult("Active Memory access is disabled.", true)));
        yield return new AgentTool("active_memory_update", "Update active memory. patch requires exactly one nonempty match; append/prepend preserve current content.",
            new JsonObjectPayload("{\"type\":\"object\",\"properties\":{\"mode\":{\"type\":\"string\",\"enum\":[\"replace\",\"append\",\"prepend\",\"patch\"]},\"content\":{\"type\":\"string\"},\"old_string\":{\"type\":\"string\"},\"new_string\":{\"type\":\"string\"}},\"required\":[\"mode\"]}"),
            (args, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!enabled() || store.BlockedNames.Count != 0) return Task.FromResult(new AgentToolResult("Active Memory access is disabled.", true));
                var mode = args.GetProperty("mode").GetString();
                lock (store)
                {
                    var current = Read();
                    if (mode == "patch") store.Edit("active_memory.md", "patch", oldString: args.GetProperty("old_string").GetString(), newString: args.GetProperty("new_string").GetString());
                    else
                    {
                        var value = args.GetProperty("content").GetString() ?? throw new ArgumentException("Active Memory content is required.");
                        var next = mode switch { "replace" => value, "append" => current + value, "prepend" => value + current,
                            _ => throw new ArgumentException("Unknown active memory mode.") };
                        try { store.Edit("active_memory.md", "replace", content: next); }
                        catch (FileNotFoundException) { store.Create("active_memory.md", next); }
                    }
                }
                return Task.FromResult(new AgentToolResult("Active Memory updated."));
            });
    }
}
