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
    // GetFolderPath normally returns an empty string until the directory
    // exists. A clean login still needs an absolute path to create it safely.
    public static string UserDataDirectory
    {
        get
        {
            var path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("No absolute local application data directory is available.");
            return Path.GetFullPath(path);
        }
    }

    public static DesktopDataPaths ForCurrentUser() => new(Path.Combine(UserDataDirectory, "AgoraDesktop"));
}

// Settings preserve unknown fields; credentials are deliberately absent from this document.
public sealed class DesktopSettingsStore
{
    private readonly DesktopDataPaths paths;
    private readonly object gate = new();
    private (DateTime WriteTime, long Length, JsonObjectPayload Payload)? cached;
    private long proxyCredentialVersion, webCredentialVersion;
    // Vault operations check these without taking the settings lock. Edits to
    // unrelated preferences must not interrupt an in-progress password entry.
    public long ProxyCredentialVersion => Volatile.Read(ref proxyCredentialVersion);
    public long WebCredentialVersion => Volatile.Read(ref webCredentialVersion);
    public DesktopSettingsStore(DesktopDataPaths paths) => this.paths = paths ?? throw new ArgumentNullException(nameof(paths));

    public WebSearchPreferences WebSearch => new(this);
    public VoiceControlPreferences Voice => new(this);
    public ConversationSearchPreferences ConversationSearch => new(this);
    public ImagePreferences Images => new(this);
    public SettingToggle ReplayReasoning => new(this, "replayReasoningInHistory", false);
    public SettingToggle Automation => new(this, "automationToolsEnabled", false);
    public SettingToggle ShellTools => new(this, "shellEnabled", true);
    public SettingToggle ShellConfirmation => new(this, "shellConfirmEnabled", true);
    public SettingToggle LocalShell => new(this, "localShellEnabled", false);
    public SettingToggle Documentation => new(this, "showDocumentationFab", true);
    public SettingToggle AutoUpdate => new(this, "desktopAutoUpdateCheck", true);
    public SettingToggle AskUser => new(this, "askUserEnabled", true);
    public SettingValue<string?> Language => new(this, "appLanguage", null);
    public SettingValue<int> QuestionTimeout => new(this, "askUserTimeoutMinutes", 5);
    public string? ReadActivePromptId() => Read().Element.TryGetProperty("activeSystemPromptId", out var id) ? id.GetString() : null;
    public InstructionPermissions Instructions => new(this);
    public TitlePreferences Titles => new(this);
    public AgentPreferences Agents => new(this);

    public JsonObjectPayload Read()
    {
        lock (gate) return ReadCore();
    }

    public JsonObjectPayload Update(Action<JsonObject> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return Edit(root => { edit(root); return true; })!;
    }

    // A conflicting edit must not publish a new document or touch the disk.
    internal JsonObjectPayload? Edit(Func<JsonObject, bool> edit)
    {
        lock (gate)
        {
            var before = ReadCore();
            var root = JsonNode.Parse(before.Json)!.AsObject();
            var executionBefore = new[] { "shellEnabled", "automationToolsEnabled" }
                .ToDictionary(key => key, key => root[key]?.DeepClone(), StringComparer.Ordinal);
            if (!edit(root)) return null;
            foreach (var entry in executionBefore)
            {
                string key = entry.Key;
                bool changed = !JsonNode.DeepEquals(root[key], entry.Value);
                if (changed && root[key]?.GetValue<bool>() == true && root["portableSuppressedExecution"] is JsonArray suppressed)
                    foreach (var item in suppressed.Where(item => item?.GetValue<string>() == key).ToArray()) suppressed.Remove(item);
            }
            if (root["version"]?.GetValue<int>() != 1) throw new InvalidDataException("Unsupported settings version.");
            var result = new JsonObjectPayload(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            bool Changed(string key)
            {
                var had = before.Element.TryGetProperty(key, out var previous);
                var has = result.Element.TryGetProperty(key, out var current);
                return had != has || had && !JsonElement.DeepEquals(previous, current);
            }
            var proxyChanged = Changed("proxyEnabled") || Changed("proxyType") || Changed("proxyHost")
                || Changed("proxyPort") || Changed("proxyUsername");
            var webChanged = Changed("webSearchEnabled") || Changed("webSearchProvider");
            Directory.CreateDirectory(paths.Root);
            // POSIX rename can overwrite a read-only target. Respect the same
            // user intent on every platform before publishing a replacement.
            if (File.Exists(paths.Settings) && (File.GetAttributes(paths.Settings) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException("Settings file is read-only.");
            var temporary = paths.Settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(System.Text.Encoding.UTF8.GetBytes(result.Json));
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, paths.Settings, overwrite: true);
                if (proxyChanged) Interlocked.Increment(ref proxyCredentialVersion);
                if (webChanged) Interlocked.Increment(ref webCredentialVersion);
                // An atomic replacement may have the same length and filesystem
                // tick as the old file. Never return a pre-publication snapshot.
                cached = null;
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
        if (cached != null)
        {
            // A replacement observed outside Edit has no known change set.
            Interlocked.Increment(ref proxyCredentialVersion);
            Interlocked.Increment(ref webCredentialVersion);
        }
        if (!payload.Element.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != 1)
            throw new InvalidDataException("Unsupported settings version; existing settings were not replaced.");
        cached = (info.LastWriteTimeUtc, info.Length, payload);
        return payload;
    }
}
