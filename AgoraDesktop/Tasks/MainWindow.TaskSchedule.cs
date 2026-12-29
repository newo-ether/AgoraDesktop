using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Page = AgoraDesktop.DesktopSettingsPage;
using Repeat = AgoraDesktop.TaskScheduleDraft.Repeat;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    // Repeat rules use Gregorian dates. Keep the user's regional formatting when
    // it matches the chosen UI language, including their preferred hour cycle.
    internal static CultureInfo TaskCalendarCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        if (UiText.Selection != "system" && culture.Name != UiText.Language &&
            !culture.Name.StartsWith(UiText.Language + "-", StringComparison.OrdinalIgnoreCase))
            culture = CultureInfo.GetCultureInfo(UiText.Language);
        if (culture.DateTimeFormat.Calendar is GregorianCalendar) return culture;
        if (culture.OptionalCalendars.OfType<GregorianCalendar>().FirstOrDefault() is not { } calendar)
            return CultureInfo.InvariantCulture;
        var gregorian = (CultureInfo)culture.Clone();
        gregorian.DateTimeFormat.Calendar = calendar;
        return gregorian;
    }

    private Control TaskScheduleEditor(TaskScheduleDraft draft, Func<bool> current, Action<bool> validate)
    {
        var host = new StackPanel();
        var culture = TaskCalendarCulture();
        bool fullDay = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H');
        void Build()
        {
            Button? repeat = null;
            bool Current() => current() && repeat is { IsLoaded: true };
            repeat = Page.Row("TaskRepeat", Get("Repeat"), draft.Label, RoundedIcons.Repeat, () =>
                OpenMessageMenu(repeat!, Enum.GetValues<Repeat>().Select(mode =>
                    new WebMenuItem("TaskRepeat" + mode, Get(mode == Repeat.Custom ? "Custom (cron)" : mode.ToString()),
                        "", () => { if (Current()) { draft.Select(mode); Build(); } }, Selected: draft.Mode == mode))), compactLabels: false);
            var rows = new System.Collections.Generic.List<Control> { repeat };
            var error = new TextBlock { Text = Get("Invalid cron expression"), FontSize = 11, LineHeight = 16, Margin = new Thickness(0, 6, 0, 0) };
            error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
            var toggle = Page.Switch("TaskEnabled", "Run on Schedule", "Pick a schedule first.", RoundedIcons.Timer,
                () => draft.Enabled, () => { if (Current()) draft.Enabled = !draft.Enabled; });
            var nextText = ((Grid)toggle.Content!).Children.OfType<StackPanel>().First().Children.OfType<TextBlock>().Last();
            TextBox? cronInput = null;
            void Validate()
            {
                bool invalid = false;
                DateTimeOffset? next = null;
                try { next = draft.Next(); }
                catch (ArgumentException) { invalid = true; }
                bool past = next.HasValue && next <= DateTimeOffset.UtcNow;
                error.IsVisible = invalid;
                cronInput?.Classes.Set("invalid", invalid);
                nextText.Text = !draft.Configured ? Get("Pick a schedule first.") :
                    past ? Get("That time has already passed.") :
                    next is { } time ? TaskString("Next run: %1$s", TaskDate(time)) : Get("Off means the task only runs when you tap Run now.");
                nextText.Bind(TextBlock.ForegroundProperty, nextText.GetResourceObservable(past ? "Error" : "Muted"));
                toggle.IsEnabled = draft.Configured && !invalid && (draft.Enabled || (next is not null && !past));
                validate(!invalid && (!draft.Enabled || (next is not null && !past)));
            }
            toggle.Click += (_, _) => { if (Current()) Validate(); };
            if (draft.Mode is not (Repeat.Custom or Repeat.Daily))
            {
                bool week = draft.Mode == Repeat.Weekly, month = draft.Mode == Repeat.Monthly;
                string title = Get(week ? "Days of Week" : month ? "Day of Month" : "On");
                string text = draft.Mode switch
                {
                    Repeat.Weekly => string.Join(", ", draft.Days.Select(day => culture.DateTimeFormat.AbbreviatedDayNames[day])),
                    Repeat.Monthly => Get("Day %1$d").Replace("%1$d", draft.Date.Day.ToString()),
                    Repeat.Yearly => draft.Date.ToString("M", culture),
                    _ => draft.Date.ToString("D", culture)
                };
                rows.Add(Page.Row("TaskOn", title, text, RoundedIcons.CalendarMonth, async () =>
                {
                    if (!Current()) return;
                    if (week)
                    {
                        if (await TaskWeekdaysAsync(draft.Days) is not { } days || !Current()) return;
                        draft.Days = days;
                    }
                    else if (month)
                    {
                        var days = Enumerable.Range(1, 31).Select(day => new TaskOption(day.ToString(), Get("Day %1$d").Replace("%1$d", day.ToString())));
                        if (await TaskOptionsAsync("Day of Month", days, draft.Date.Day.ToString()) is not { } picked || !Current()) return;
                        draft.Date = new DateOnly(2000, 1, int.Parse(picked));
                    }
                    else
                    {
                        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, draft.Zone).DateTime);
                        if (await PickDateAsync(draft.Date, draft.Mode == Repeat.Yearly, today) is not { } date || !Current()) return;
                        draft.Date = date;
                    }
                    Build();
                }, compactLabels: false));
            }
            if (draft.Mode == Repeat.Custom)
            {
                var field = cronInput = MaterialControls.TextField("TaskCron", draft.Expression);
                field.FontSize = 13;
                field.PlaceholderText = Get("min hour day month weekday");
                field.TextChanging += (_, _) => { if (!Current()) return; draft.Expression = field.Text ?? ""; Validate(); };
                var fields = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { field, error } };
                rows.Add(Page.IconFieldRow("TaskCronField", RoundedIcons.Code, Get("Custom (cron)"), fields));
            }
            else
            {
                rows.Add(Page.Row("TaskAt", Get("At"), draft.Time.ToString(fullDay ? "HH:mm" : "h:mm tt", culture), RoundedIcons.Schedule, async () =>
                {
                    if (!Current()) return;
                    if (await PickTimeAsync(draft.Time, fullDay) is not { } time || !Current()) return;
                    draft.Time = time;
                    draft.Select(draft.Mode);
                    Build();
                }, compactLabels: false));
            }
            rows.Add(toggle);
            host.Children.Clear();
            host.Children.Add(Page.Group("Schedule", rows.ToArray()));
            Validate();
        }
        Build();
        return host;
    }
}
