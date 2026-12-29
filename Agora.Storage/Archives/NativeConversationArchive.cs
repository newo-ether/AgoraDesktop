using System.IO.Compression;
using System.Text.Json;

namespace Agora.Storage;

public sealed record NativeArchiveResult(int Conversations, IReadOnlyList<string> Warnings)
{
    public int ReusedConversations { get; init; }
    public bool CompleteExport { get; init; }
    public int Memories { get; init; }
    public int SystemPrompts { get; init; }
    public int Settings { get; init; }
}

// The ZIP writer reads a private SQLite snapshot, never the foreground graph connection.
public static class NativeConversationArchive
{
    public static NativeArchiveResult Export(SqliteConversationStore source, string destination, string workspace, CancellationToken token = default,
        IReadOnlyList<JsonElement>? tasks = null, IReadOnlyList<JsonElement>? loops = null, string? mediaRoot = null,
        IReadOnlyDictionary<string, string>? portableEntries = null, bool includeConversations = true, string? portableFont = null, string? baselinePath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        Directory.CreateDirectory(workspace);
        string snapshot = Path.Combine(workspace, "archive-" + Guid.NewGuid().ToString("N") + ".sqlite");
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string delta = temporary + ".delta";
        try
        {
            if (includeConversations) source.CaptureArchiveSnapshot(snapshot);
            using var store = new SqliteConversationStore(snapshot);
            if (includeConversations && loops is not null) store.SetArchivedLoops(loops);
            var conversations = includeConversations ? store.ReadConversations() : [];
            var categories = new List<string>();
            if (includeConversations) categories.Add("conversations");
            foreach (string name in portableEntries?.Keys ?? [])
            {
                NativeArchive.ValidateName(name);
                if (name == "system_prompts.json") { if (!categories.Contains("system_prompts")) categories.Add("system_prompts"); }
                else if (name == "settings.json") { if (!categories.Contains("settings")) categories.Add("settings"); }
                else if (name.StartsWith("memories/", StringComparison.Ordinal)) { if (!categories.Contains("memories")) categories.Add("memories"); }
                else throw new InvalidDataException("Unsupported portable export entry.");
            }
            if (categories.Count == 0) throw new InvalidOperationException("Select at least one export category.");
            token.ThrowIfCancellationRequested();
            using var baseline = includeConversations ? NativeArchiveBaseline.Open(baselinePath, token) : null;
            var reused = conversations.Select(conversation => (conversation.Id, Item: baseline?.Reusable(conversation)))
                .Where(pair => pair.Item is not null).ToDictionary(pair => pair.Id, pair => pair.Item!, StringComparer.Ordinal);
            var retained = reused.Values.SelectMany(item => item.Media.Append(item.Entry)).ToHashSet(StringComparer.Ordinal);
            var warnings = new List<string>();
            bool complete;
            if (includeConversations && baselinePath is not null && baseline is null)
                warnings.Add("Incremental baseline was not usable; wrote a complete archive.");
            using (var file = new FileStream(baseline is null ? temporary : delta, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var media = new NativeArchiveMedia(mediaRoot ?? Path.Combine(workspace, "media"), token, destination: zip);
                    var resources = new Dictionary<string, string[]>(StringComparer.Ordinal);
                    Write(zip, "manifest.json", writer => JsonSerializer.Serialize(writer, new
                    {
                        agora_export_version = 6, app_version = "AgoraDesktop", exported_at = DateTimeOffset.UtcNow.ToString("O"),
                        categories = categories.ToArray(), has_api_keys = false, incremental_baseline = 1
                    }));
                    foreach (var conversation in conversations)
                    {
                        token.ThrowIfCancellationRequested();
                        if (reused.TryGetValue(conversation.Id, out var old)) { resources.Add(conversation.Id, old.Media); continue; }
                        media.Referenced.Clear();
                        WriteConversation(zip, store, conversation.Id, workspace, token, media);
                        resources.Add(conversation.Id, media.Referenced.ToArray());
                    }
                    if (includeConversations) Write(zip, "conv/index.json", writer =>
                    {
                        writer.WriteStartObject(); writer.WritePropertyName("conversations"); writer.WriteStartArray();
                        foreach (var conversation in conversations)
                            JsonSerializer.Serialize(writer, new { id = conversation.Id, dataChangedAt = conversation.DataChangedAt,
                                entry = NativeArchive.ConversationEntry(conversation.Id), mediaEntries = resources[conversation.Id] });
                        writer.WriteEndArray(); writer.WriteEndObject();
                    });
                    if (includeConversations) Write(zip, "conv/tasks.json", writer =>
                    {
                        writer.WriteStartObject(); writer.WritePropertyName("tasks"); writer.WriteStartArray();
                        foreach (var task in tasks ?? []) { token.ThrowIfCancellationRequested(); task.WriteTo(writer); }
                        writer.WriteEndArray(); writer.WriteEndObject();
                    });
                    foreach (var entry in portableEntries ?? new Dictionary<string, string>())
                    {
                        token.ThrowIfCancellationRequested();
                        using var output = zip.CreateEntry(entry.Key, CompressionLevel.Optimal).Open();
                        using var writer = new StreamWriter(output, new System.Text.UTF8Encoding(false, true));
                        writer.Write(entry.Value);
                    }
                    if (portableFont is not null)
                    {
                        if (!categories.Contains("settings")) throw new InvalidDataException("Font requires the Settings category.");
                        using var input = new FileStream(portableFont, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var output = zip.CreateEntry("custom_font/font", CompressionLevel.Optimal).Open();
                        NativeSettingsFont.Copy(input, output, token);
                    }
                    complete = media.Warnings.Count == 0;
                    warnings.AddRange(media.Warnings);
                }
                file.Flush(flushToDisk: true);
            }
            if (baseline is not null) baseline.Assemble(delta, temporary, retained, token);
            baseline?.Dispose();
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return new(conversations.Count, warnings) { ReusedConversations = reused.Count, CompleteExport = complete };
        }
        finally
        {
            if (File.Exists(delta)) File.Delete(delta);
            if (File.Exists(temporary)) File.Delete(temporary);
            DeleteSnapshot(snapshot);
        }
    }

    public static NativeArchiveResult Import(SqliteConversationStore destination, NativeArchive archive, bool replace, string workspace, CancellationToken token = default,
        string? mediaRoot = null, AutomationStore? automation = null, Func<string?, string?>? resolvePromptId = null,
        Action? beforeCommit = null)
    {
        if (!archive.Categories.Contains("conversations")) throw new InvalidOperationException("Conversations category is not present.");
        var tasks = automation is null ? [] : AutomationStore.DecodeNativeTasks(archive.TaskRecords(token));
        var loops = automation is null ? [] : AutomationStore.DecodeNativeLoops(archive.GraphRecords(token).Where(record => record.Array == "loops").Select(record => record.Value));
        Directory.CreateDirectory(workspace);
        string snapshot = Path.Combine(workspace, "import-" + Guid.NewGuid().ToString("N") + ".sqlite");
        using var media = new NativeArchiveMedia(mediaRoot ?? Path.Combine(workspace, "media"), token, source: archive);
        try
        {
            int count;
            using (var staging = new SqliteConversationStore(snapshot))
            {
                staging.StageNativeGraph(archive, token, media, resolvePromptId);
                count = staging.ReadConversations().Count;
            }
            token.ThrowIfCancellationRequested();
            beforeCommit?.Invoke();
            if (automation is null) destination.ImportNativeSnapshot(snapshot, replace, token);
            else automation.ImportNativeSnapshot(destination, snapshot, replace, tasks, loops, token);
            media.Publish();
            var warnings = archive.Warnings.Concat(media.Warnings).ToList();
            if (tasks.Count != 0 || loops.Count != 0) warnings.Add("Imported Tasks and Loops are disabled; no occurrence was started or replayed.");
            return new(count, warnings.Distinct(StringComparer.Ordinal).ToArray());
        }
        finally { DeleteSnapshot(snapshot); }
    }

    private static void WriteConversation(ZipArchive zip, SqliteConversationStore store, string id, string workspace,
        CancellationToken token, NativeArchiveMedia media)
    {
        string staged = Path.Combine(workspace, "conversation-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(file)) { store.WriteNativeConversation(writer, id, token, media); writer.Flush(); }
                file.Position = 0;
                using var output = zip.CreateEntry(NativeArchive.ConversationEntry(id), CompressionLevel.Optimal).Open();
                byte[] buffer = new byte[65536]; int read;
                while ((read = file.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); output.Write(buffer, 0, read); }
            }
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private static void Write(ZipArchive zip, string name, Action<Utf8JsonWriter> write)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        using var writer = new Utf8JsonWriter(stream); write(writer); writer.Flush();
    }
    private static void DeleteSnapshot(string path)
    {
        foreach (string suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(path + suffix)) File.Delete(path + suffix);
    }
}
