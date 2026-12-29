using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record AgentLimits(int Total, int Concurrent);

public sealed class AgentLimitSettings
{
    private readonly DesktopSettingsStore settings;
    private readonly AgentCapacity capacity;

    internal AgentLimitSettings(DesktopSettingsStore settings, AgentCapacity capacity)
    {
        this.settings = settings;
        this.capacity = capacity;
    }

    public AgentLimits Read() => Limits(settings.Read().Element);

    internal static AgentLimits Limits(JsonElement value)
    {
        int ReadInt(string name, int fallback)
        {
            if (!value.TryGetProperty(name, out var field)) return fallback;
            if (!field.TryGetInt32(out var number) || number is < 1 or > 16)
                throw new InvalidDataException("Invalid numeric setting: " + name);
            return number;
        }
        var total = ReadInt("subagentMaxTotal", 16);
        return new(total, Math.Min(total, ReadInt("subagentMaxConcurrent", 4)));
    }

    public AgentLimits? ChangeTotal(AgentLimits displayed, int total) => Apply(displayed, total, null);
    public AgentLimits? ChangeConcurrent(AgentLimits displayed, int concurrent) => Apply(displayed, null, concurrent);
    internal void Set(int total, int concurrent) => Apply(null, total, concurrent);

    private sealed class LimitChanged : Exception { }

    private AgentLimits? Apply(AgentLimits? displayed, int? total, int? concurrent)
    {
        AgentLimits? result = null;
        try
        {
            settings.Update(root =>
            {
                if (displayed != null)
                {
                    var current = Limits(JsonSerializer.SerializeToElement(root));
                    if (total != null && displayed.Total != current.Total ||
                        concurrent != null && (displayed.Concurrent != current.Concurrent || concurrent > current.Total))
                        throw new LimitChanged();
                    total ??= current.Total;
                    concurrent ??= current.Concurrent;
                }
                int max = Math.Clamp(total!.Value, 1, 16);
                result = new(max, Math.Clamp(concurrent!.Value, 1, max));
                root["subagentMaxTotal"] = result.Total;
                root["subagentMaxConcurrent"] = result.Concurrent;
            });
        }
        catch (LimitChanged) { return null; }
        // Never enter the capacity monitor while holding the store's lock.
        capacity.Pulse();
        return result;
    }
}
