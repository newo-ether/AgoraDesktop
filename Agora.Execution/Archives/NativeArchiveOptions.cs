using Agora.Storage;

namespace Agora.Execution;

public enum NativeImportStrategy { Skip, Merge, Replace }
public sealed record NativeImportSelection(NativeImportStrategy Conversations = NativeImportStrategy.Merge,
    NativeImportStrategy Memories = NativeImportStrategy.Skip, NativeImportStrategy SystemPrompts = NativeImportStrategy.Skip,
    NativeImportStrategy Settings = NativeImportStrategy.Skip);
public sealed record NativeExportSelection(bool Conversations = true, bool Memories = true, bool SystemPrompts = true, bool Settings = false);
public sealed record NativeArchivePreview(int Conversations, int Messages, int Tasks, int Memories, int SystemPrompts, int Settings = 0);
