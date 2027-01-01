using Agora.Storage;

namespace Agora.Execution;

internal sealed class InstructionStorageException(Exception error) : IOException("Instruction storage unavailable.", error);

// Keep synchronized libraries and the live voice overlay scoped to this process.
internal sealed class PromptLibrary
{
    internal volatile HashSet<string> BlockedPrompts = [];
    internal Sync.LibraryGrants? InstructionGrants { get; set; }
    public InstructionFileStore Memories { get; }
    public InstructionFileStore Skills { get; }
    public InstructionFileStore ActiveMemory { get; }
    private readonly Func<string, bool, bool> ReadSwitch;

    internal PromptLibrary(string root, Func<string, bool, bool> readSwitch)
    {
        ReadSwitch = readSwitch;
        string? boundary = OperatingSystem.IsLinux() ? root : null;
        Memories = new(Path.Combine(root, "memories", "memory_db"), "memory_meta.json", boundary);
        ActiveMemory = new(Path.Combine(root, "memories"), "active_meta.json", boundary);
        Skills = new(Path.Combine(root, "skills", "skill_db"), "skill_meta.json", boundary);
    }

    public bool SkillReadEnabled => ReadSwitch("accessSkills", false);
    public bool SkillModifyPreference => ReadSwitch("accessSkillsModify", SkillReadEnabled);
    public bool SkillModifyEnabled => SkillReadEnabled && SkillModifyPreference;

    private volatile Tuple<string, string?>? voiceCall;

    public bool IsVoiceCall(string conversationId) => voiceCall?.Item1 == conversationId;

    public void SetVoiceCall(string? conversationId, string? cut = null) =>
        voiceCall = conversationId is null ? null : Tuple.Create(conversationId, cut);

    internal CompiledPrompt ApplyVoice(CompiledPrompt prompt, string? conversationId)
    {
        if (voiceCall is not { } call || conversationId != call.Item1) return prompt;
        const string note = "You are in a live voice call with the user. Reply concisely in natural spoken language, " +
            "avoiding Markdown tables, bullet lists, and long code blocks unless specifically requested.";
        var cut = call.Item2 is { Length: > 0 } ? "\n[Your previous spoken reply was interrupted. Continue naturally without repeating already-spoken content.]" : "";
        return prompt with { System = string.IsNullOrWhiteSpace(prompt.System) ? note + cut : prompt.System + "\n\n" + note + cut };
    }

    internal IReadOnlyDictionary<string, string> BuildPromptValues(string? conversationId, string model, IEnumerable<string> referencedVariables, ChatControls controls)
    {
        try { return ReadPromptValues(conversationId, model, referencedVariables, controls); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            throw new InstructionStorageException(error);
        }
    }

    private IReadOnlyDictionary<string, string> ReadPromptValues(string? conversationId, string model, IEnumerable<string> referencedVariables, ChatControls controls)
    {
        var variables = referencedVariables.ToHashSet(StringComparer.Ordinal);
        string active = "";
        if (variables.Contains("active_memory") && ReadSwitch("accessActiveMemory", true))
            try
            {
                if (ActiveMemory.BlockedNames.Count != 0) throw new InvalidOperationException("Review the Active Memory conflict before sending.");
                active = ActiveMemory.Read("active_memory.md");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        return PromptTemplate.Values(DateTimeOffset.Now, model, active,
            variables.Contains("skill_catalog") && SkillReadEnabled ? Skills.SkillCatalog() : "",
            variables.Contains("memory_catalog") && ReadSwitch("accessSavedMemories", true) &&
                (conversationId == null || !ChatToolGroups.DisabledGroups(controls.ChatSettings(conversationId)).Contains("memory")) ? Memories.Catalog() : "");
    }
}
