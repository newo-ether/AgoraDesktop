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
