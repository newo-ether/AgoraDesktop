using Agora.Storage;

namespace Agora.Execution;

public interface ISystemPromptCatalog
{
    IReadOnlyList<SystemPromptChoice> ReadSystemPrompts();
    JsonObjectPayload ReadSystemPromptDefinition(string id);
    void SetDefaultSystemPrompt(string id);
    void SaveSystemPromptDefinition(JsonObjectPayload definition, JsonObjectPayload? expected = null);
    void DeleteSystemPrompt(string id, JsonObjectPayload expected);
}

public sealed partial class DesktopRuntime : ISystemPromptCatalog { }
