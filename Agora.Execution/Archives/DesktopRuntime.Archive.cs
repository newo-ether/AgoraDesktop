using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public enum NativeImportStrategy { Skip, Merge, Replace }
public sealed record NativeImportSelection(NativeImportStrategy Conversations = NativeImportStrategy.Merge,
    NativeImportStrategy Memories = NativeImportStrategy.Skip, NativeImportStrategy SystemPrompts = NativeImportStrategy.Skip,
    NativeImportStrategy Settings = NativeImportStrategy.Skip);
public sealed record NativeExportSelection(bool Conversations = true, bool Memories = true, bool SystemPrompts = true, bool Settings = false);
public sealed record NativeArchivePreview(int Conversations, int Messages, int Tasks, int Memories, int SystemPrompts, int Settings = 0);

public sealed partial class DesktopRuntime
{
    private readonly object archiveCategoryGate = new();
    private string ArchiveWorkspace => Path.Combine(Paths.Root, "archive-work");

    public Task<NativeArchiveResult> ExportConversationsAsync(string destination, CancellationToken token = default) =>
        ExportArchiveAsync(destination, new(true, false, false), token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection, CancellationToken token = default) =>
        ExportArchiveAsync(destination, selection, null, token);

    public Task<NativeArchiveResult> ExportArchiveAsync(string destination, NativeExportSelection selection, string? baselinePath,
        CancellationToken token = default) => Task.Run(() =>
    {
        lock (archiveCategoryGate)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            var settings = JsonNode.Parse(Settings.Read().Json)!.AsObject();
            var warnings = new List<string>(); string? font = null; int settingCount = 0;
            if (selection.Memories)
                foreach (var entry in NativeInstructionArchive.Capture(Memories, Skills, ActiveMemory)) entries.Add(entry.Key, entry.Value);
            if (selection.SystemPrompts)
                entries.Add("system_prompts.json", settings["systemPrompts"] is { } prompts
                    ? NativePromptArchive.Read(JsonSerializer.SerializeToElement(prompts)).ToJsonString() : "[]");
            if (selection.Settings)
            {
                var snapshot = NativeSettingsArchive.Capture(settings);
                font = NativeSettingsFont.Capture(settings["portableFontPath"]?.GetValue<string>(), Paths.Root);
                if (font is null)
                {
                    snapshot.Values.Remove("customFontName");
                    if (snapshot.Values["fontPreference"]?.GetValue<string>() == "custom")
                    { snapshot.Values["fontPreference"] = "app_default"; warnings.Add("Custom font unavailable; exported the default font preference."); }
                }
                entries.Add("settings.json", snapshot.Values.ToJsonString()); settingCount = snapshot.Values.Count;
                warnings.AddRange(snapshot.Warnings);
            }
            var result = NativeConversationArchive.Export(Store, destination, ArchiveWorkspace, token,
                selection.Conversations ? Automation.ExportNativeTasks() : [], selection.Conversations ? Automation.ExportNativeLoops() : [],
                Path.Combine(Paths.Root, "media"), entries, selection.Conversations, font, baselinePath);
            return result with { Memories = entries.Keys.Count(name => name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)),
                SystemPrompts = selection.SystemPrompts ? JsonNode.Parse(entries["system_prompts.json"])!.AsArray().Count : 0,
                CompleteExport = result.CompleteExport && warnings.Count == 0,
                Settings = settingCount, Warnings = result.Warnings.Concat(warnings).Distinct(StringComparer.Ordinal).ToArray() };
        }
    }, token);

    public NativeArchivePreview PreviewArchive(NativeArchive archive, CancellationToken token = default)
    {
        int conversations = 0, messages = 0, tasks = 0, memories = 0, prompts = 0, settings = 0;
        if (archive.Categories.Contains("conversations"))
        {
            foreach (var record in archive.GraphRecords(token))
                if (record.Array == "conversations") conversations++; else if (record.Array == "messages") messages++;
            tasks = archive.TaskRecords(token).Count();
        }
        if (archive.Categories.Contains("memories"))
        {
            var snapshot = NativeInstructionArchive.Read(archive, token);
            memories = snapshot.Memories.Count + snapshot.Skills.Count + (snapshot.ActiveMemory is null ? 0 : 1);
        }
        if (archive.Categories.Contains("system_prompts")) prompts = NativePromptArchive.Read(archive.ReadJson("system_prompts.json")).Count;
        if (archive.Categories.Contains("settings"))
        { NativeSettingsFont.Validate(archive); settings = NativeSettingsArchive.Read(archive.ReadJson("settings.json")).Values.Count; }
        return new(conversations, messages, tasks, memories, prompts, settings);
    }

    internal Sync.LibraryGrants? InstructionGrants { get; set; }

    public Task<NativeArchiveResult> ImportConversationsAsync(NativeArchive archive, bool replace, CancellationToken token = default) =>
        ImportArchiveAsync(archive, new(replace ? NativeImportStrategy.Replace : NativeImportStrategy.Merge), token);

    public Task<NativeArchiveResult> ImportArchiveAsync(NativeArchive archive, NativeImportSelection selection, CancellationToken token = default) => Task.Run(async () =>
    {
        foreach (var (category, strategy) in new[] { ("conversations", selection.Conversations), ("memories", selection.Memories),
            ("system_prompts", selection.SystemPrompts), ("settings", selection.Settings) })
        {
            if (!Enum.IsDefined(strategy)) throw new ArgumentException("Unknown archive strategy.");
            if (strategy != NativeImportStrategy.Skip && !archive.Categories.Contains(category))
                throw new InvalidOperationException("Selected archive category is missing: " + category);
        }
        var instructionSnapshot = selection.Memories == NativeImportStrategy.Skip ? null : NativeInstructionArchive.Read(archive, token);
        var importedPrompts = selection.SystemPrompts == NativeImportStrategy.Skip ? null : NativePromptArchive.Read(archive.ReadJson("system_prompts.json"));
        var importedSettings = selection.Settings == NativeImportStrategy.Skip ? null : NativeSettingsArchive.Read(archive.ReadJson("settings.json"));
        if (Store.NewChatSync.Pair is { } pair && InstructionGrants is { } grants)
        {
            if (importedPrompts != null) grants.Invalidate(pair, 1);
            if (instructionSnapshot != null)
                for (int kind = 2; kind <= 4; kind++) grants.Invalidate(pair, kind);
        }
        using var font = importedSettings is null ? null : NativeSettingsFont.Stage(archive, Paths.Root, token);
        return await Host.MutateArchiveAsync(() =>
        {
            lock (archiveCategoryGate)
            lock (automationGate)
            {
                if (automationRuns.Count != 0) throw new InvalidOperationException("Wait for active Tasks to finish before importing data.");
                token.ThrowIfCancellationRequested();
                NativePromptPlan? promptPlan = null;
                if (importedPrompts != null)
                {
                    var current = Settings.Read().Element.TryGetProperty("systemPrompts", out var prompts) && prompts.ValueKind != JsonValueKind.Null
                        ? NativePromptArchive.Read(prompts) : new JsonArray();
                    promptPlan = NativePromptArchive.Plan(current, importedPrompts, selection.SystemPrompts == NativeImportStrategy.Replace);
                }
                var warnings = new List<string>(); JsonObject? before = null, published = null;
                void PublishSettings()
                {
                    if (promptPlan == null && importedSettings == null) return;
                    JsonObject? staged = null;
                    Settings.Update(root =>
                    {
                        before = (JsonObject)root.DeepClone();
                        promptPlan?.Publish(root);
                        if (importedSettings is not null)
                        {
                            string? ResolvePrompt(string? id)
                            {
                                var resolved = promptPlan != null ? promptPlan.Resolve(id)
                                    : NativePromptPlan.ResolveExisting(root["systemPrompts"] as JsonArray, id);
                                if (id != null && resolved == null)
                                    warnings.Add("Active System Prompt was not found; selection cleared: " + id);
                                return resolved;
                            }
                            var plan = NativeSettingsArchive.Apply(root, importedSettings, selection.Settings == NativeImportStrategy.Replace, ResolvePrompt);
                            // An explicit import after upgrade is a new user choice, even on a fresh install.
                            if (root.ContainsKey("contextCompactPrompt")) root[CompactPromptMigration] = true;
                            warnings.AddRange(plan.Warnings);
                            if (font is not null) root["portableFontPath"] = font.Path;
                            else if (selection.Settings == NativeImportStrategy.Replace) root.Remove("portableFontPath");
                            if (font is not null) warnings.Add("Custom font bytes retained for round trip; font was not activated on this desktop.");
                        }
                        staged = (JsonObject)root.DeepClone();
                    });
                    published = staged;
                }
                NativeArchiveResult result;
                try
                {
                    if (selection.Conversations != NativeImportStrategy.Skip)
                        result = NativeConversationArchive.Import(Store, archive, selection.Conversations == NativeImportStrategy.Replace,
                            ArchiveWorkspace, token, Path.Combine(Paths.Root, "media"), Automation,
                            promptPlan is null ? null : promptPlan.Resolve, PublishSettings);
                    else { PublishSettings(); result = new(0, archive.Warnings.ToArray()); }
                }
                catch
                {
                    if (published is not null && before is not null) Settings.Update(root =>
                    {
                        if (JsonNode.DeepEquals(root, published))
                        {
                            root.Clear();
                            foreach (var entry in before) root.Add(entry.Key, entry.Value?.DeepClone());
                            return;
                        }
                        foreach (string key in before.Select(entry => entry.Key).Union(published.Select(entry => entry.Key)))
                            if (!JsonNode.DeepEquals(before[key], published[key]) && JsonNode.DeepEquals(root[key], published[key]))
                            { if (before.ContainsKey(key)) root[key] = before[key]?.DeepClone(); else root.Remove(key); }
                    });
                    throw;
                }
                font?.Publish(); warnings.AddRange(result.Warnings);
                int instructionCount = 0;
                if (instructionSnapshot is not null)
                {
                    try
                    {
                        NativeInstructionArchive.Restore(instructionSnapshot, Memories, Skills, ActiveMemory, selection.Memories == NativeImportStrategy.Replace);
                        instructionCount = instructionSnapshot.Memories.Count + instructionSnapshot.Skills.Count + (instructionSnapshot.ActiveMemory is null ? 0 : 1);
                    }
                    catch (Exception error) { warnings.Add("Memories category failed: " + error.Message); }
                }
                foreach (var category in archive.Categories)
                    if (category switch { "conversations" => selection.Conversations == NativeImportStrategy.Skip,
                        "memories" => selection.Memories == NativeImportStrategy.Skip, "system_prompts" => selection.SystemPrompts == NativeImportStrategy.Skip,
                        "settings" => selection.Settings == NativeImportStrategy.Skip, _ => true })
                        warnings.Add("Skipped category: " + category);
                return result with { Warnings = warnings.Distinct(StringComparer.Ordinal).ToArray(), Memories = instructionCount,
                    SystemPrompts = promptPlan?.Count ?? 0, Settings = importedSettings?.Values.Count ?? 0 };
            }
        }, token).ConfigureAwait(false);
    }, token);
}
