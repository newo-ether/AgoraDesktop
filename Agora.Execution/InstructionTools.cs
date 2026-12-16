using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

public static class InstructionTools
{
    public static IEnumerable<AgentTool> Saved(InstructionFileStore store, string kind, Func<bool> enabled)
    {
        const string fields = "\"name\":{\"type\":\"string\"},\"names\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}," +
            "\"operation\":{\"type\":\"string\",\"enum\":[\"replace\",\"patch\",\"rename\",\"describe\"]}," +
            "\"content\":{\"type\":\"string\"},\"old_string\":{\"type\":\"string\"},\"new_string\":{\"type\":\"string\"}," +
            "\"new_name\":{\"type\":\"string\"},\"description\":{\"type\":\"string\"}";
        foreach (var operation in new[] { "list", "read", "create", "edit", "delete" })
        {
            var action = operation;
            var name = action + "_" + kind + (action == "list" ? "_files" : "_file");
            var required = action is "list" or "read" ? "" : action == "create" ? "\"name\",\"content\"" :
                action == "edit" ? "\"name\",\"operation\"" : "\"name\"";
            yield return new AgentTool(name, action + " saved " + kind + " Markdown files. Edit applies only the selected operation; patch requires one exact match.",
                new JsonObjectPayload("{\"type\":\"object\",\"properties\":{" + fields + "},\"required\":[" + required + "]}"), (args, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!enabled()) return Task.FromResult(new AgentToolResult("Instruction access is disabled.", true));
                    string Required(string field) => args.GetProperty(field).GetString() ?? throw new ArgumentException("Required instruction field is null.");
                    string? Optional(string field) => args.TryGetProperty(field, out var value) ? value.GetString() : null;
                    string result;
                    switch (action)
                    {
                        case "list": result = JsonSerializer.Serialize(new { type = name, files = store.List() }); break;
                        case "read":
                            result = args.TryGetProperty("names", out var names) && names.GetArrayLength() > 0
                                ? string.Join("\n\n", names.EnumerateArray().Select(item => "--- " + item.GetString() + " ---\n" + store.Read(item.GetString()!)))
                                : store.Read(Required("name"));
                            break;
                        case "create": store.Create(Required("name"), Required("content"), Optional("description") ?? ""); result = "File created."; break;
                        case "edit":
                            var edit = Required("operation");
                            store.Edit(Required("name"), edit, content: edit == "replace" ? Required("content") : null,
                                oldString: edit == "patch" ? Required("old_string") : null, newString: edit == "patch" ? Required("new_string") : null,
                                newName: edit == "rename" ? Required("new_name") : null, description: edit == "describe" ? Required("description") : null);
                            result = "File updated.";
                            break;
                        case "delete": store.Delete(Required("name")); result = "File deleted."; break;
                        default: throw new ArgumentException("Unknown instruction action.");
                    }
                    return Task.FromResult(new AgentToolResult(result));
                });
        }
    }

    public static IEnumerable<AgentTool> Active(InstructionFileStore store, Func<bool> enabled)
    {
        string Read() { try { return store.Read("active_memory.md"); } catch (FileNotFoundException) { return ""; } catch (DirectoryNotFoundException) { return ""; } }
        yield return new AgentTool("read_active_memory", "Read the current stored active memory.", JsonObjectPayload.Empty,
            (_, _) => Task.FromResult(enabled() ? new AgentToolResult(Read()) : new AgentToolResult("Active Memory access is disabled.", true)));
        yield return new AgentTool("update_active_memory", "Update active memory. patch requires exactly one nonempty match; append/prepend preserve current content.",
            new JsonObjectPayload("{\"type\":\"object\",\"properties\":{\"mode\":{\"type\":\"string\",\"enum\":[\"replace\",\"append\",\"prepend\",\"patch\"]},\"content\":{\"type\":\"string\"},\"old_string\":{\"type\":\"string\"},\"new_string\":{\"type\":\"string\"}},\"required\":[\"mode\"]}"),
            (args, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (!enabled()) return Task.FromResult(new AgentToolResult("Active Memory access is disabled.", true));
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
