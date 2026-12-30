using System.Text.Json;

namespace Agora.Storage;

// Only typed references are shared. Reclamation remains a store transaction.
internal static class ConversationMediaReferences
{
    // Only files in the managed media directory are eligible. A message cannot trigger a
    // filesystem lookup of an imported path, network share or external file.
    internal static Dictionary<string, long> MediaSizes(string mediaDirectory, CancellationToken token)
    {
        var root = new DirectoryInfo(mediaDirectory);
        var result = new Dictionary<string, long>(HostFileSystem.Comparer);
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;
        foreach (var file in root.EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            token.ThrowIfCancellationRequested();
            if (file.Exists) result[file.FullName] = file.Length;
        }
        return result;
    }

    internal static void AddPath(HashSet<string> paths, string? path)
    {
        if (path is not null && Path.IsPathFullyQualified(path))
            paths.Add(path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
    }

    internal static void AddToolImage(HashSet<string> paths, string? source, bool preview)
    {
        AddPath(paths, source);
        // Generated previews have an app-owned twin with the same generated name.
        if (preview && Path.GetDirectoryName(source) is { } folder && Path.GetFileName(folder) == "tool-media"
            && Guid.TryParseExact(Path.GetFileNameWithoutExtension(source), "N", out _)
            && Path.GetDirectoryName(folder) is { } root)
            AddPath(paths, Path.Combine(root, "generated", Path.GetFileName(source)!));
    }

    internal static void ReadMessageMedia(JsonElement payload, HashSet<string> paths, string scope = "row")
    {
        // Only typed attachment fields establish ownership. Arbitrary tool arguments,
        // user text and remote URLs must never become deletion candidates.
        static void Visit(JsonElement node, HashSet<string> paths, string scope)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in node.EnumerateArray()) Visit(item, paths, scope);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;
            foreach (var field in node.EnumerateObject())
            {
                var value = field.Value;
                switch (scope, field.Name)
                {
                    case ("row", "images") or ("draftAttachments", "processedFrames" or "preRenderedPaths")
                        when value.ValueKind == JsonValueKind.Array:
                        foreach (var image in value.EnumerateArray())
                            if (image.ValueKind == JsonValueKind.String) AddPath(paths, image.GetString());
                        break;
                    case ("segments" or "toolCallJson", "toolImages") when value.ValueKind == JsonValueKind.Array:
                        foreach (var image in value.EnumerateArray())
                        {
                            if (image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("path", out var path)
                                || path.ValueKind != JsonValueKind.String) continue;
                            AddToolImage(paths, path.GetString(), image.TryGetProperty("previewOnly", out var preview)
                                && preview.ValueKind == JsonValueKind.True);
                        }
                        break;
                    case ("items", "originalUri") or ("imageArtifacts", "path") or ("draftAttachments", "localPath" or "uri")
                        when value.ValueKind == JsonValueKind.String:
                        AddPath(paths, value.GetString());
                        break;
                    case ("row", "attachmentMeta" or "toolCallJson" or "draftAttachments")
                        when value.ValueKind == JsonValueKind.String:
                        try
                        {
                            using var embedded = JsonDocument.Parse(value.GetString()!);
                            Visit(embedded.RootElement, paths, field.Name);
                        }
                        catch (JsonException) { /* Legacy text without structured attachment references. */ }
                        break;
                    case ("row", "segments" or "attachmentMeta" or "draftAttachments" or "toolCallJson"):
                    case ("attachmentMeta", "items"):
                    case ("items", "imageArtifacts"):
                        Visit(value, paths, field.Name);
                        break;
                }
            }
        }
        Visit(payload, paths, scope);
    }
}
