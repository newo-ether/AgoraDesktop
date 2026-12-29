namespace Agora.Execution;

// All operations run under automationGate. Scheduled work can only use a
// configuration selected in this session. A revoked slot stays reserved so a
// late tool callback cannot register a previously selected key as an external one.
internal sealed class ProviderBindings
{
    private readonly record struct Slot(string? Owner, string? QualifiedModel, OpenAiChatConfiguration? Configuration)
    {
        public bool External => Owner is null && Configuration is not null;
    }

    private Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    internal OpenAiChatConfiguration? Active { get; private set; }

    internal OpenAiChatConfiguration? ForAutomation(string model) => slots.GetValueOrDefault(model).Configuration;

    internal void Register(OpenAiChatConfiguration configuration)
    {
        if (!slots.TryGetValue(configuration.Model, out var current) || current.External)
            slots[configuration.Model] = new(null, null, configuration);
    }

    internal void Activate(string provider, OpenAiChatConfiguration configuration)
    {
        slots[configuration.Model] = new(provider, null, configuration);
        Active = configuration;
    }

    internal void Track(string provider, OpenAiChatConfiguration configuration) =>
        slots[configuration.Model] = new(provider, configuration.ApiModel, configuration);

    internal void Move(string previous, string? name)
    {
        foreach (var (model, slot) in slots.ToArray())
        {
            if (slot.Owner != previous) continue;
            slots[model] = default;
            if (name == null) continue;
            // Old task definitions resolve to this canonical name through their
            // persisted identity. An old string alone must not act as an alias.
            var target = slot.QualifiedModel is { } apiModel ? name + ":" + apiModel : model;
            slots[target] = slot with { Owner = name };
        }
    }

    internal void RevokeCatalog()
    {
        Active = null;
        foreach (var (model, slot) in slots)
            if (!slot.External) slots[model] = default;
    }

    internal void Refresh(ProviderCatalogSnapshot catalog, string? activeProvider, string? activeModel)
    {
        OpenAiChatConfiguration? Resolve(string owner, string model, bool qualified)
        {
            try { return catalog.Resolve(new(owner, model), qualified); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }

        var next = new Dictionary<string, Slot>(StringComparer.Ordinal);
        foreach (var (model, slot) in slots)
        {
            if (slot.Owner is not { } owner)
            {
                next[model] = slot;
                continue;
            }
            var config = Resolve(owner, slot.QualifiedModel ?? model, slot.QualifiedModel != null);
            next[model] = config == null ? default : slot with { Configuration = config };
        }
        var active = activeProvider != null && activeModel != null ? Resolve(activeProvider, activeModel, false) : null;
        if (active != null) next[active.Model] = new(activeProvider, null, active);
        slots = next;
        Active = active;
    }
}
