using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Storage;

public sealed class DesktopDataPaths
{
    public string Root { get; }
    public string Database => Path.Combine(Root, "conversations.sqlite");
    public string Settings => Path.Combine(Root, "settings.json");
    public DesktopDataPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Data root must be absolute.", nameof(root));
        Root = Path.GetFullPath(root);
    }
    public static DesktopDataPaths ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgoraDesktop"));
}

// Settings preserve unknown fields; credentials are deliberately absent from this document.
public sealed class DesktopSettingsStore
{
    private readonly DesktopDataPaths paths;
    private readonly object gate = new();
    private (DateTime WriteTime, long Length, JsonObjectPayload Payload)? cached;
    public DesktopSettingsStore(DesktopDataPaths paths) => this.paths = paths ?? throw new ArgumentNullException(nameof(paths));

    public JsonObjectPayload Read()
    {
        lock (gate) return ReadCore();
    }

    public JsonObjectPayload Update(Action<JsonObject> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        lock (gate)
        {
            var root = JsonNode.Parse(ReadCore().Json)!.AsObject();
            var executionBefore = new[] { "shellEnabled", "automationToolsEnabled" }
                .ToDictionary(key => key, key => root[key]?.DeepClone(), StringComparer.Ordinal);
            edit(root);
            foreach (var entry in executionBefore)
            {
                string key = entry.Key;
                bool changed = !JsonNode.DeepEquals(root[key], entry.Value);
                if (changed && root[key]?.GetValue<bool>() == true && root["portableSuppressedExecution"] is JsonArray suppressed)
                    foreach (var item in suppressed.Where(item => item?.GetValue<string>() == key).ToArray()) suppressed.Remove(item);
            }
            if (root["version"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported settings version.");
            var result = new JsonObjectPayload(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Directory.CreateDirectory(paths.Root);
            var temporary = paths.Settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(System.Text.Encoding.UTF8.GetBytes(result.Json));
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, paths.Settings, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return result;
        }
    }

    private JsonObjectPayload ReadCore()
    {
        if (!File.Exists(paths.Settings)) return new JsonObjectPayload("{\"version\":1}");
        var info = new FileInfo(paths.Settings);
        if (cached is { } hit && hit.Length == info.Length && hit.WriteTime == info.LastWriteTimeUtc) return hit.Payload;
        var payload = new JsonObjectPayload(File.ReadAllText(paths.Settings));
        if (!payload.Element.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != 1)
            throw new InvalidDataException("Unsupported settings version; existing settings were not replaced.");
        cached = (info.LastWriteTimeUtc, info.Length, payload);
        return payload;
    }
}
