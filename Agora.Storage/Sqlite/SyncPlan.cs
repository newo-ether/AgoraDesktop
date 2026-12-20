using System.Text.Json;

namespace Agora.Storage;

// Two fixed writers. Each field has at most two incomparable vector heads.
// The value is native JSON, null is a deliberate clear. No head means unknown.
internal sealed record SyncPlan(SyncPlan.Head[] Todo, SyncPlan.Head[] Goal)
{
    internal sealed record Head(long A, long D, string? Value);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);
    internal static readonly SyncPlan Empty = new([], []);
    internal string Encode() => JsonSerializer.Serialize(this, Format);

    internal static SyncPlan Read(string json)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<SyncPlan>(json, Format);
            if (plan?.Todo == null || plan.Goal == null) throw new InvalidDataException();
            return Empty.Merge(plan);
        }
        catch (JsonException e) { throw new InvalidDataException("Invalid Plan", e); }
    }

    internal static void ValidateValue(string? raw, bool goal)
    {
        if (raw == null) return;
        using var doc = JsonDocument.Parse(raw);
        var obj = doc.RootElement;
        if (goal)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("objective", out var objective) ||
                string.IsNullOrWhiteSpace(objective.GetString()) || !obj.TryGetProperty("status", out var status) ||
                status.GetString() is not ("active" or "paused" or "blocked" or "complete"))
                throw new InvalidDataException("Invalid Goal");
        }
        else
        {
            foreach (var item in obj.EnumerateArray())
                if (!item.TryGetProperty("content", out var content) || string.IsNullOrWhiteSpace(content.GetString()) ||
                    item.TryGetProperty("status", out var status) && status.GetString() is not ("pending" or "in_progress" or "completed"))
                    throw new InvalidDataException("Invalid Todo");
        }
    }

    private static Head[] Union(Head[] local, Head[] remote, bool goal)
    {
        if (remote.Length > 2) throw new InvalidDataException();
        var heads = local.Concat(remote).Distinct().ToArray();
        foreach (var h in heads)
        {
            if (h is null || h.A is < 0 or > 9007199254740991 || h.D is < 0 or > 9007199254740991 ||
                h.A + h.D == 0 || heads.Any(other => other != null && other.A == h.A && other.D == h.D && other != h))
                throw new InvalidDataException("Invalid Plan version");
            ValidateValue(h.Value, goal);
        }
        var result = heads.Where(h => !heads.Any(other => other != h && other.A >= h.A && other.D >= h.D))
            .OrderByDescending(h => h.D).ToArray();
        if (result.Length > 2) throw new InvalidDataException();
        return result;
    }

    internal SyncPlan Merge(SyncPlan other) => new(Union(Todo, other.Todo, false), Union(Goal, other.Goal, true));

    private static Head[] Observe(Head[] heads, string? value, bool force)
    {
        if (!force && heads.FirstOrDefault()?.Value == value) return heads;
        return [new(heads.Select(h => h.A).DefaultIfEmpty().Max(), heads.Select(h => h.D).DefaultIfEmpty().Max() + 1, value)];
    }

    internal SyncPlan Observe(string? todo, string? goal, bool? writeGoal = null) =>
        new(Observe(Todo, todo, writeGoal == false), Observe(Goal, goal, writeGoal == true));
}
