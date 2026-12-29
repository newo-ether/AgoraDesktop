using Agora.Storage;

namespace Agora.Execution;

public interface IModelLabels
{
    DesktopModelNames ReadModelNames();
}

public interface IImageModels : IModelLabels
{
    IReadOnlyList<DesktopModelReference> ReadEnabledModels();
    IReadOnlyList<DesktopModelReference> ImageGenerationModels();
}

public interface IChatModelChoices : IModelLabels
{
    IReadOnlyList<ChatModelChoice> ReadChoices();
}

public interface IContextSettings : IChatModelChoices
{
    DesktopContextOptions ReadContextOptions();
    void ConfigureContext(DesktopContextOptions options);
}

public interface ITitleSettings : IChatModelChoices
{
    bool AutoGenerateTitle { get; }
    bool TitleNotifications { get; }
    string? TitleModel { get; }
    string TitlePrompt { get; }
}

public interface IThinkingSettings
{
    DesktopThinkingOptions ReadThinkingOptions();
    void ConfigureThinking(DesktopThinkingOptions options);
    bool ReplayReasoning { get; }
}

public interface IGenerationSettings : IThinkingSettings
{
    GenerationParameters ReadGenerationDefaults(DesktopModelReference? model = null);
    void ConfigureGenerationDefault(string field, double? value);
    bool ShellEnabled { get; }
    bool LocalShellEnabled { get; }
    bool AttachmentAsFile(string type);
    void ConfigureAttachmentAsFile(string type, bool asFile);
}

public interface IAgentSettings : IChatModelChoices
{
    bool TodoEnabled { get; }
    bool GoalEnabled { get; }
    bool PlanAfterCompact { get; }
    bool SubagentsEnabled { get; }
    bool SubagentDeletionEnabled { get; }
    bool GroupSubagents { get; }
    int SubagentTotal { get; }
    int SubagentConcurrent { get; }
    string? RecommendedAgentModel { get; }
    string[] AgentModels();
    void SetAgentLimits(int total, int concurrent);
}

public sealed partial class DesktopRuntime : IGenerationSettings, IContextSettings, ITitleSettings, IAgentSettings, IImageModels
{
    // The selector needs the same filtered and ordered choices as chat, without
    // exposing the selected provider's authenticated configuration to settings.
    IReadOnlyList<ChatModelChoice> IChatModelChoices.ReadChoices() => ReadChatModels(null).Choices;
}
