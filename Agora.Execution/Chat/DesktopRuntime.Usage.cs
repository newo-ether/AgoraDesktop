using System.Text.Json;
using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public UsageLedger Usage { get; }
    internal OpenAiChatClient MeteredClient() => new(http)
    {
        RecordUsage = (model, data) => Usage.Record(UsageStats.FromResponse(model, data, DateTimeOffset.UtcNow))
    };
}

public sealed record UsageDay(DateOnly Date, long Tokens, long Requests);
public sealed record UsageModel(string Model, long Tokens, long Requests);
public sealed record UsageStats(IReadOnlyDictionary<DateOnly, UsageDay> Activity, long Total, long Requests, int Streak, int Longest,
    long Input, long Output, long Cached, double? HitRate, UsageDay[] Days, UsageModel[] Models)
{
    private const long BucketMillis = 900_000;
    internal static UsageEntry FromResponse(string model, JsonElement? data, DateTimeOffset when)
    {
        static long? Count(JsonElement? obj, string key) => obj is { ValueKind: JsonValueKind.Object } source &&
            source.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt64(out var n) && n >= 0 ? n : null;
        var input = Count(data, "prompt_tokens") ?? 0;
        var output = Count(data, "completion_tokens") ?? 0;
        long? cached = data is { ValueKind: JsonValueKind.Object } usage && usage.TryGetProperty("prompt_tokens_details", out var details)
            ? Count(details, "cached_tokens") : null;
        return new(when.ToUnixTimeMilliseconds() / BucketMillis, model, 1, Count(data, "total_tokens") ?? 0,
            input, output, cached ?? 0, cached.HasValue ? input : 0);
    }

    public static UsageStats Calculate(IReadOnlyList<UsageEntry> rows, DateOnly today, int period, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var dated = rows.Select(entry => (Row: entry, Date: DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            DateTimeOffset.FromUnixTimeMilliseconds(entry.Bucket * BucketMillis), zone).DateTime))).ToArray();
        var activity = dated.GroupBy(x => x.Date).ToDictionary(g => g.Key,
            g => new UsageDay(g.Key, g.Sum(x => x.Row.Tokens), g.Sum(x => x.Row.Requests)));
        int longest = 0, streak = 0;
        DateOnly? previous = null;
        foreach (var day in activity.Keys.Where(d => d <= today && activity[d].Requests > 0).Order())
        {
            streak = previous?.DayNumber == day.DayNumber - 1 ? streak + 1 : 1;
            longest = Math.Max(longest, streak);
            previous = day;
        }
        if (previous?.DayNumber < today.DayNumber - 1) streak = 0;
        var start = period > 0 ? today.AddDays(1 - period) : activity.Keys.Append(today).Min();
        var selected = dated.Where(x => x.Date >= start && x.Date <= today).Select(x => x.Row).ToArray();
        var bars = Enumerable.Range(0, today.DayNumber - start.DayNumber + 1).Select(i => start.AddDays(i))
            .Select(d => activity.GetValueOrDefault(d) ?? new UsageDay(d, 0, 0)).ToArray();
        var models = selected.GroupBy(x => x.Model).Select(g => new UsageModel(g.Key, g.Sum(x => x.Tokens), g.Sum(x => x.Requests)))
            .OrderByDescending(m => m.Tokens).ThenBy(m => m.Model).ToArray();
        long reported = selected.Sum(x => x.ReportedInput), cached = selected.Sum(x => x.Cached);
        return new(activity, rows.Sum(x => x.Tokens), rows.Sum(x => x.Requests), streak, longest,
            selected.Sum(x => x.Input), selected.Sum(x => x.Output), cached, reported > 0 ? cached / (double)reported : null, bars, models);
    }
}
