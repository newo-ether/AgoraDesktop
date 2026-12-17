using System;
using System.Globalization;
using System.Linq;
using Agora.Runtime;
using Agora.Storage;

namespace AgoraDesktop;

// A custom expression is kept verbatim until the owner selects a preset.
internal sealed class TaskScheduleDraft
{
    public enum Repeat { Once, Daily, Weekly, Monthly, Yearly, Custom }
    public Repeat Mode { get; private set; } = Repeat.Daily;
    public TimeOnly Time { get; set; } = new(9, 0);
    public DateOnly Date { get; set; }
    public int[] Days { get; set; }
    public string Expression { get; set; } = "";
    public bool Enabled { get; set; }
    public TimeZoneInfo Zone { get; }
    private readonly DateTimeOffset? originalOnce;
    public bool Configured { get; private set; }

    public TaskScheduleDraft(ScheduledAgentTask? task)
    {
        Zone = task is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(task.TimeZone);
        Date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, Zone).DateTime);
        Days = [(int)Date.DayOfWeek];
        Enabled = task?.Enabled == true;
        if (task?.RunAt is { } once)
        {
            var local = TimeZoneInfo.ConvertTime(once, Zone);
            originalOnce = local;
            Date = DateOnly.FromDateTime(local.DateTime);
            Time = TimeOnly.FromDateTime(local.DateTime);
            Mode = Repeat.Once;
            Configured = true;
            return;
        }
        Expression = task?.Cron ?? "0 9 * * *";
        Configured = Expression.Length > 0;
        if (!Configured) return;
        Mode = Repeat.Custom;
        var parts = Expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 || !int.TryParse(parts[0], out int minute) || minute is < 0 or > 59 ||
            !int.TryParse(parts[1], out int hour) || hour is < 0 or > 23) return;
        Time = new TimeOnly(hour, minute);
        if (parts[2] == "*" && parts[3] == "*")
        {
            if (parts[4] == "*") Mode = Repeat.Daily;
            else if (parts[4].Split(',').All(day => int.TryParse(day, out int n) && n is >= 0 and <= 7))
            {
                Mode = Repeat.Weekly;
                Days = parts[4].Split(',').Select(day => int.Parse(day, CultureInfo.InvariantCulture) % 7).Distinct().Order().ToArray();
            }
        }
        else if (parts[4] == "*" && int.TryParse(parts[2], out int day) && day is >= 1 and <= 31)
        {
            if (parts[3] == "*") { Mode = Repeat.Monthly; Date = new DateOnly(2000, 1, day); }
            else if (int.TryParse(parts[3], out int month) && month is >= 1 and <= 12 && day <= DateTime.DaysInMonth(2000, month))
            { Mode = Repeat.Yearly; Date = new DateOnly(2000, month, day); }
        }
    }

    public void Select(Repeat next)
    {
        Configured = true;
        if (next == Mode) return;
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, Zone);
        if (next == Repeat.Custom) Expression = Mode == Repeat.Once ? $"{Time.Minute} {Time.Hour} * * *" : Cron;
        if (next == Repeat.Once)
        {
            bool hasDate = Mode is Repeat.Yearly or Repeat.Monthly;
            int month = Mode == Repeat.Yearly ? Date.Month : today.Month;
            Date = hasDate ? new DateOnly(today.Year, month, Math.Min(Date.Day, DateTime.DaysInMonth(today.Year, month)))
                : DateOnly.FromDateTime(today.DateTime);
            if (Date.ToDateTime(Time) <= today.DateTime) Date = hasDate ? Date.AddYears(1) : Date.AddDays(1);
        }
        if (next == Repeat.Yearly && Mode == Repeat.Monthly)
            Date = new DateOnly(2000, today.Month, Math.Min(Date.Day, DateTime.DaysInMonth(2000, today.Month)));
        Mode = next;
    }

    public string Label => UiText.Get(Mode == Repeat.Custom ? "Custom (cron)" : Mode.ToString());
    public string Cron => !Configured ? "" : Mode switch
    {
        Repeat.Once => "",
        Repeat.Custom => Expression.Trim(),
        Repeat.Weekly when Days.Length > 0 => $"{Time.Minute} {Time.Hour} * * {string.Join(",", Days)}",
        Repeat.Monthly => $"{Time.Minute} {Time.Hour} {Date.Day} * *",
        Repeat.Yearly => $"{Time.Minute} {Time.Hour} {Date.Day} {Date.Month} *",
        _ => $"{Time.Minute} {Time.Hour} * * *"
    };
    public DateTimeOffset? RunAt
    {
        get
        {
            if (Mode != Repeat.Once) return null;
            var local = Date.ToDateTime(Time);
            // An unchanged wall time may be the first of two occurrences during a DST overlap.
            if (originalOnce is { } original && original.DateTime == local) return original.ToUniversalTime();
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Zone));
        }
    }
    public DateTimeOffset? Next()
    {
        if (!Configured) return null;
        return RunAt ?? CronExpression.Parse(Cron).Next(DateTimeOffset.UtcNow, Zone);
    }
}
