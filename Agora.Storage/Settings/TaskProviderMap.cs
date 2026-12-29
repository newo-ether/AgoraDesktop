using System.Text.Json.Nodes;

namespace Agora.Storage;

// Scheduled tasks use "Provider:model". Unchanged legacy names have an implicit
// identity. Only a rename or deletion needs a local entry in the settings file.
public readonly record struct TaskModelSelection(string Model)
{
    internal string? ProviderIdentity { get; }
    internal TaskModelSelection(string model, string? identity) : this(model) => ProviderIdentity = identity;
}

public sealed class TaskProviderMap
{
    private const string Field = "desktopTaskProviderIds";
    private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);

    public TaskProviderMap(JsonObject settings)
    {
        if (settings[Field] is not { } map) return;
        foreach (var (name, value) in map.AsObject())
        {
            if (value?.GetValue<string>() is not { Length: > 0 } id || !owners.TryAdd(id, name))
                throw new InvalidDataException("Invalid scheduled provider identity.");
            names[name] = id;
        }
    }

    public static void Move(JsonObject settings, string previous, string? name)
    {
        if (previous == name) return;
        var current = new TaskProviderMap(settings);
        settings[Field] ??= new JsonObject();
        var map = settings[Field]!.AsObject();
        if (name != null) map[name] = current.names.GetValueOrDefault(previous) ?? "legacy:" + previous;
        // Reserve the old name for a different provider. There is no default
        // fallback for a removed identity, even if the model itself is identical.
        map[previous] = Guid.NewGuid().ToString("N");
    }

    public TaskModelSelection Select(string model)
    {
        int split = model.IndexOf(':');
        return new(model, split > 0 ? names.GetValueOrDefault(model[..split]) : null);
    }

    public string? Resolve(TaskModelSelection selection)
    {
        string model = selection.Model;
        int split = model.IndexOf(':');
        if (split <= 0) return model;
        var original = model[..split];
        if (selection.ProviderIdentity == null && !names.ContainsKey(original)) return model;
        var identity = selection.ProviderIdentity ?? "legacy:" + original;
        return owners.TryGetValue(identity, out var name) ? name + model[split..] : null;
    }
}
