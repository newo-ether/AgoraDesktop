using System.Text.Json.Nodes;
using Agora.Storage;
using NativeLibrary = System.Collections.Generic.Dictionary<int, byte[]>;
using Agora.Runtime.Sync;
using static Agora.Execution.Sync.Wire;
using RecordMap = System.Collections.Generic.Dictionary<int, string>;

namespace Agora.Execution.Sync;

internal sealed record LibraryItem(string Key, string Stamp, Func<NativeLibrary> Content);
internal sealed class LibraryNameCollision : Exception;
internal interface ILibraryOwner
{
    void Isolate(int kind, HashSet<string> names) { }
    LibraryItem[] Items(int kind);
    void Publish(int kind, string key, NativeLibrary? before, NativeLibrary? after);
}

internal sealed class LibraryNative : ILibraryOwner
{
    private readonly DesktopRuntime runtime;
    private readonly string root;
    internal LibraryNative(DesktopRuntime runtime, string root)
    {
        this.runtime = runtime;
        this.root = root;
        runtime.Skills.LibraryMoved += (a, b) => Move(2, a, b);
        runtime.Memories.LibraryMoved += (a, b) => Move(3, a, b);
    }

    public void Isolate(int kind, HashSet<string> names)
    {
        if (kind == 1) runtime.BlockedPrompts = names;
        else Store(kind).BlockedNames = names;
    }

    private string Link(int kind, string name) => Path.Combine(root, "handles", kind.ToString(), Hex(Hash(Utf8.GetBytes(name))));
    private void Move(int kind, string old, string? name)
    {
        string path = Link(kind, old);
        if (!File.Exists(path)) return;
        if (name != null) LibraryCodec.Save(Link(kind, name), File.ReadAllBytes(path));
        File.Delete(path);
    }
    private string Handle(int kind, string name)
    {
        if (kind == 4) return "active";
        string file = Link(kind, name);
        if (!File.Exists(file)) LibraryCodec.Save(file, PeerIdentity.Random());
        return Hex(Bytes(File.ReadAllBytes(file)));
    }

    private static readonly string[] Roles = ["systemItems", "userItems", "assistantItems"];
    private static NativeLibrary Prompt(JsonObject entry)
    {
        List<object[]> Items(string field) => (entry[field]?.AsArray() ?? []).Select(node => new object[] {
            node!["type"]!.GetValue<string>() switch { "PREDEFINED" => 1, "CUSTOM" => 0, _ => throw Bad() },
            node["value"]?.GetValue<string>() ?? "" }).ToList();
        var system = Items(Roles[0]);
        if (system.Count == 0 && entry["content"]?.GetValue<string>() is string text && !string.IsNullOrWhiteSpace(text))
            system.Add([0, text]);
        var user = Items(Roles[1]);
        if (user.Count == 0) user = [.. Items("userPrependItems"), new object[] { 1, "prompt" }, .. Items("userPostpendItems")];
        var assistant = Items(Roles[2]);
        foreach (var items in new[] { user, assistant })
            if (!items.Any(i => (int)i[0] == 1 && (string)i[1] == "prompt")) items.Add([1, "prompt"]);
        return new() { [1] = Utf8.GetBytes(entry["title"]!.GetValue<string>()),
            [2] = Pack(new object[] { system.ToArray(), user.ToArray(), assistant.ToArray() }, true, Limit) };
    }
    private static JsonObject Entry(string id, NativeLibrary value)
    {
        var entry = new JsonObject { ["id"] = id, ["title"] = Utf8.GetString(value[1]), ["content"] = "",
            ["builtInMigrationVersion"] = BuiltInSystemPrompt.Version,
            ["userPrependItems"] = new JsonArray(), ["userPostpendItems"] = new JsonArray() };
        foreach (var (name, items) in Roles.Zip(LibraryCodec.Template(value[2])))
        {
            var role = new JsonArray();
            foreach (var item in ArrayOf(items))
            {
                var pair = ArrayOf(item, 2);
                role.Add(new JsonObject { ["id"] = Guid.NewGuid().ToString(),
                    ["type"] = Number(pair[0]) == 1 ? "PREDEFINED" : "CUSTOM", ["value"] = Str(pair[1]) });
            }
            entry[name] = role;
        }
        return entry;
    }

    private InstructionFileStore Store(int kind) => kind switch
    {
        2 => runtime.Skills, 3 => runtime.Memories, 4 => runtime.ActiveMemory, _ => throw Bad()
    };
    internal static bool Equal(NativeLibrary? a, NativeLibrary? b) => a == null ? b == null :
        b != null && a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && Same(p.Value, v));

    public LibraryItem[] Items(int kind)
    {
        if (kind == 1)
        {
            var settings = JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject();
            var all = (settings["systemPrompts"]?.AsArray() ?? []).OfType<JsonObject>().ToArray();
            var stock = Prompt(BuiltInSystemPrompt.Create(settings["appLanguage"]?.GetValue<string>()));
            var first = all.FirstOrDefault(e => Equal(Prompt(e), stock));
            return all.Where(e => e != first).Select(e => new LibraryItem(e["id"]!.GetValue<string>(), Hex(Hash(Utf8.GetBytes(e.ToJsonString()))), () => Prompt(e))).ToArray();
        }
        var store = Store(kind);
        return store.WithSnapshot(() => store.List().Where(f => kind != 4 || f.Name == "active_memory.md").Select(f =>
            new LibraryItem(Handle(kind, f.Name), Hex(Hash(Encode(f.Name, Hash(Utf8.GetBytes(f.Description)), store.ModifiedTicks(f.Name)))), () =>
            {
                var bytes = Utf8.GetBytes(store.Read(f.Name));
                return kind == 4 ? new NativeLibrary { [5] = bytes } : new NativeLibrary {
                    [3] = Utf8.GetBytes(LibraryCodec.Name(f.Name)), [4] = Utf8.GetBytes(f.Description), [5] = bytes };
            })).ToArray());
    }

    public void Publish(int kind, string key, NativeLibrary? before, NativeLibrary? after)
    {
        if (kind == 1)
        {
            runtime.Settings.Update(settings =>
            {
                var list = settings["systemPrompts"]?.AsArray() ?? new JsonArray();
                var old = list.OfType<JsonObject>().SingleOrDefault(p => p["id"]!.GetValue<string>() == key);
                Check(Equal(old == null ? null : Prompt(old), before));
                if (old == null) { if (after != null) list.Add(Entry(key, after)); }
                else if (after == null) list.Remove(old);
                else list[list.IndexOf(old)] = Entry(key, after);
                settings["systemPrompts"] ??= list;
            });
            return;
        }

        var store = Store(kind);
        store.WithSnapshot(() =>
        {
            Check(Equal(Items(kind).SingleOrDefault(i => i.Key == key)?.Content(), before));
            StoredInstructionFile FileOf(NativeLibrary v) => kind == 4 ? new("active_memory.md", Utf8.GetString(v[5])) :
                new(LibraryCodec.Name(Utf8.GetString(v[3])), Utf8.GetString(v[5]), Utf8.GetString(v[4]));
            var old = before == null ? null : FileOf(before);
            if (after == null)
            {
                if (old != null) store.Delete(old.Name);
                return true;
            }
            var next = FileOf(after);
            if (store.List().Any(f => f.Name != old?.Name && string.Equals(f.Name.Normalize(), next.Name.Normalize(), StringComparison.OrdinalIgnoreCase)))
                throw new LibraryNameCollision();
            if (old == null)
            {
                if (kind != 4) LibraryCodec.Save(Link(kind, next.Name), Convert.FromHexString(key));
                store.Create(next.Name, next.Content, next.Description);
            }
            else store.Save(old, next);
            return true;
        });
    }
}
