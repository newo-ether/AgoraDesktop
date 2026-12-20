using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public InstructionFileStore Memories { get; private set; } = null!;
    public InstructionFileStore Skills { get; private set; } = null!;
    public InstructionFileStore ActiveMemory { get; private set; } = null!;
    private void InitializeInstructions()
    {
        Memories = new(Path.Combine(Paths.Root, "memories", "memory_db"), "memory_meta.json");
        ActiveMemory = new(Path.Combine(Paths.Root, "memories"), "active_meta.json");
        Skills = new(Path.Combine(Paths.Root, "skills", "skill_db"), "skill_meta.json");
    }

    public bool SkillReadEnabled => ReadSwitch("accessSkills", false);
    public bool SkillModifyPreference => ReadSwitch("accessSkillsModify", SkillReadEnabled);
    public bool SkillModifyEnabled => SkillReadEnabled && SkillModifyPreference;

    public AskUserController Questions { get; } = new();
    private AgentToolRegistry Tools(string conversationId, OpenAiChatConfiguration configuration) => BuildTools(conversationId, configuration, false);
    public bool ReplayReasoning => ReadSwitch("replayReasoningInHistory", false);

    private OpenAiChatConfiguration ResolveInstructions(OpenAiChatConfiguration configuration, string? conversationId = null, string? promptId = null)
    {
        var result = ConfigurePlan(ConfigureImages(ResolveGenerationParameters(configuration, conversationId).WithPromptProjection(token =>
            ResolveVoicePromptAsync(configuration, conversationId, token, promptId))
            .WithMediaRoot(Path.Combine(Paths.Root, "media"))), conversationId);
        result.ReplayReasoning = ReplayReasoning;
        result.ErrorLanguage = ToolStrings.Language(Settings.Read().Element.TryGetProperty("appLanguage", out var language)
            && language.ValueKind == System.Text.Json.JsonValueKind.String ? language.GetString() : null);
        if (conversationId != null)
            result.LocalFilesAvailable = () => CanLinkAttachments(conversationId);
        return result;
    }

    private IReadOnlyDictionary<string, string> BuildPromptValues(string model, IEnumerable<string> referencedVariables)
    {
        var variables = referencedVariables.ToHashSet(StringComparer.Ordinal);
        string active = "";
        if (variables.Contains("active_memory") && ReadSwitch("accessActiveMemory", true))
            try { active = ActiveMemory.Read("active_memory.md"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        return PromptTemplate.Values(DateTimeOffset.Now, model, active,
            variables.Contains("skill_catalog") && SkillReadEnabled ? Skills.SkillCatalog() : "",
            variables.Contains("memory_catalog") && ReadSwitch("accessSavedMemories", true) ? Memories.Catalog() : "");
    }
}
