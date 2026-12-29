using Agora.Storage;

namespace Agora.Execution;

public sealed class GenerationParameterEdit
{
    private readonly Func<GenerationParameters, Task> commit;
    public GenerationParameters Initial { get; }
    public GenerationParameters Defaults { get; }

    internal GenerationParameterEdit(GenerationParameters initial, GenerationParameters defaults,
        Func<GenerationParameters, Task> commit)
    {
        Initial = initial;
        Defaults = defaults;
        this.commit = commit;
    }

    public Task SaveAsync(GenerationParameters draft)
    {
        draft.Validate();
        return commit(draft);
    }
}

public sealed partial class DesktopRuntime
{
    public GenerationParameterEdit EditGenerationParameters(string id, DesktopModelReference? model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var target = Store.ReadChatHeader(id);
        var initial = target == null ? ReadGenerationParameters(id) : GenerationParameters.FromConversation(target);
        return new(initial, ReadGenerationDefaults(model), draft => Host.OpenConversation(id).MutateIdleGraphAsync(() =>
        {
            // A deleted conversation must never become a new draft. Equally,
            // a draft that has already started cannot receive a stale edit.
            if (target == null)
            {
                if (Store.ReadChatHeader(id) != null || ReadGenerationParameters(id) != initial)
                    throw new InvalidOperationException("Conversation changed.");
                draftGenerationParameters[id] = draft;
            }
            else Store.PatchConversationSettings(id, draft.ToJson(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                requireIdle: true, expected: target, expectedGeneration: initial);
            return true;
        }));
    }
}
