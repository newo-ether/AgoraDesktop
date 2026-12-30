using Agora.Storage;

namespace Agora.Execution;

// All publication runs under automationGate. Scheduled work can only use a
// configuration selected in this session. A revoked slot stays reserved so a
// late tool callback cannot register a previously selected key as an external one.
internal sealed class ProviderBindings
{
    private readonly record struct Slot(string? Owner, string? QualifiedModel, OpenAiChatConfiguration? Configuration)
    {
        public bool External => Owner is null && Configuration is not null;
    }

    private Dictionary<string, Slot> slots = new(StringComparer.Ordinal);
    private OpenAiChatConfiguration? activeConfiguration;
    internal OpenAiChatConfiguration? Active => Available(activeConfiguration);

    private static OpenAiChatConfiguration? Available(OpenAiChatConfiguration? config) =>
        config?.AccountTransport?.Current?.Invoke() == false ? null : config;

    internal OpenAiChatConfiguration? ForAutomation(string model) => Available(slots.GetValueOrDefault(model).Configuration);

    // Startup disables all loops. Their authority exists only for the live
    // conversation and changes on an explicit selection, even of the same ID.
    private sealed record LoopTarget(TaskModelSelection Selection, Uri? Endpoint, Func<bool>? Current);
    private readonly Dictionary<string, LoopTarget> loops = new(StringComparer.Ordinal);

    internal void StartLoop(string conversation, TaskModelSelection selection)
    {
        var config = ForAutomation(selection.Model);
        loops[conversation] = new(selection, config?.Endpoint, config?.AccountTransport?.Current);
    }

    internal void Select(string conversation, TaskModelSelection selection, OpenAiChatConfiguration config)
    {
        Track(config.CatalogProvider!, config);
        if (loops.ContainsKey(conversation))
            loops[conversation] = new(selection, config.Endpoint, config.AccountTransport?.Current);
    }

    internal void StopLoop(string conversation) => loops.Remove(conversation);

    internal OpenAiChatConfiguration? ForLoop(string conversation, string? model, TaskProviderMap providers)
    {
        if (!loops.TryGetValue(conversation, out var target) || target.Current?.Invoke() == false ||
            providers.Resolve(target.Selection) is not { } resolved ||
            model != target.Selection.Model && model != resolved) return null;
        var config = ForAutomation(resolved);
        return target.Endpoint == null || config?.Endpoint == target.Endpoint ? config : null;
    }

    internal void Register(OpenAiChatConfiguration configuration)
    {
        if (!slots.TryGetValue(configuration.Model, out var current) || current.External)
            slots[configuration.Model] = new(null, null, configuration);
    }

    internal void Activate(string provider, OpenAiChatConfiguration configuration)
    {
        slots[configuration.Model] = new(provider, null, configuration);
        activeConfiguration = configuration;
    }

    internal void Track(string provider, OpenAiChatConfiguration configuration) =>
        slots[configuration.Model] = new(provider, configuration.ApiModel, configuration);

    private static void Move(Dictionary<string, Slot> slots, string previous, string? name)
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
        activeConfiguration = null;
        foreach (var (model, slot) in slots)
            if (!slot.External) slots[model] = default;
    }

    internal delegate bool PreparedRefresh(Func<bool>? commit = null);

    internal PreparedRefresh PrepareRefresh(ProviderCatalogSnapshot catalog, string? activeProvider, string? activeModel,
        object publicationGate, string? previous = null, string? name = null)
    {
        Dictionary<string, Slot> observed;
        lock (publicationGate) observed = new(slots, StringComparer.Ordinal);

        OpenAiChatConfiguration? Resolve(string owner, string model, bool qualified)
        {
            try { return catalog.Resolve(new(owner, model), qualified); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }

        var proposed = observed;
        if (previous != null && previous != name)
        {
            proposed = new(observed, StringComparer.Ordinal);
            Move(proposed, previous, name);
        }
        var next = new Dictionary<string, Slot>(StringComparer.Ordinal);
        foreach (var (model, slot) in proposed)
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
        // Recheck under the same publication gate. A new automation binding
        // or account login cannot be overwritten by a delayed keyring lookup.
        return commit =>
        {
            if (!catalog.AccountsCurrent || observed.Count != slots.Count ||
                observed.Any(pair => !slots.TryGetValue(pair.Key, out var current) || current != pair.Value)) return false;
            if (commit != null && !commit()) return false;
            slots = next;
            activeConfiguration = active;
            return true;
        };
    }
}
