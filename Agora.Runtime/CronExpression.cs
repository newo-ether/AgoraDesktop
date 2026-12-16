using System.Globalization;

namespace Agora.Runtime;

public sealed class CronExpression
{
    private readonly HashSet<int>[] fields;
    private readonly bool dayRestricted, weekdayRestricted;
    private CronExpression(HashSet<int>[] fields, bool dayRestricted, bool weekdayRestricted)
    { this.fields = fields; this.dayRestricted = dayRestricted; this.weekdayRestricted = weekdayRestricted; }
    public static CronExpression Parse(string expression)
    {
        var parts = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5) throw new ArgumentException("A cron schedule requires five fields.");
        int[] minimum = [0, 0, 1, 1, 0], maximum = [59, 23, 31, 12, 7];
        var fields = new HashSet<int>[5];
        for (int field = 0; field < 5; field++)
        {
            var values = fields[field] = [];
            foreach (var term in parts[field].Split(','))
            {
                var stepped = term.Split('/');
                if (stepped.Length is < 1 or > 2) throw new ArgumentException("Invalid cron step.");
                int Number(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new ArgumentException("Invalid cron number.");
                int step = stepped.Length == 2 ? Number(stepped[1]) : 1;
                if (step <= 0) throw new ArgumentException("Cron steps must be positive.");
                int first, last;
                if (stepped[0] == "*") { first = minimum[field]; last = maximum[field]; }
                else
                {
                    var range = stepped[0].Split('-');
                    if (range.Length is < 1 or > 2) throw new ArgumentException("Invalid cron range.");
                    first = Number(range[0]); last = range.Length == 2 ? Number(range[1]) : stepped.Length == 2 ? maximum[field] : first;
                }
                if (first < minimum[field] || last > maximum[field] || first > last) throw new ArgumentException("Cron value is outside its field.");
                for (long value = first; value <= last; value += step) values.Add(field == 4 && value == 7 ? 0 : (int)value);
            }
        }
        return new(fields, parts[2] != "*", parts[4] != "*");
    }
    public DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo zone)
    {
        var instant = DateTimeOffset.FromUnixTimeSeconds((after.ToUnixTimeSeconds() / 60 + 1) * 60);
        var deadline = instant.AddYears(8);
        while (instant <= deadline)
        {
            var local = TimeZoneInfo.ConvertTime(instant, zone);
            bool day = fields[2].Contains(local.Day), weekday = fields[4].Contains((int)local.DayOfWeek);
            bool matches = fields[3].Contains(local.Month) && (dayRestricted && weekdayRestricted ? day || weekday : day && weekday);
            if (matches && fields[1].Contains(local.Hour) && fields[0].Contains(local.Minute)) return instant;
            // UTC stepping retains both occurrences in a DST overlap and never invents a gap instant.
            instant = instant.AddMinutes(!matches ? Math.Max(1, 60 - local.Minute) : !fields[1].Contains(local.Hour) ? Math.Max(1, 60 - local.Minute) : 1);
        }
        return null;
    }
}
