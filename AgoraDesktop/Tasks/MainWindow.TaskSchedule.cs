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
    private Control TaskScheduleEditor(TaskScheduleDraft draft, Action<bool> validate)
    {
        var host = new StackPanel();
        void Build()
        {
            Button? repeat = null;
            repeat = Page.Row("TaskRepeat", Get("Repeat"), draft.Label, RoundedIcons.Repeat, () =>
                OpenMessageMenu(repeat!, Enum.GetValues<Repeat>().Select(mode =>
                    new WebMenuItem("TaskRepeat" + mode, Get(mode == Repeat.Custom ? "Custom (cron)" : mode.ToString()),
                        "", () => { draft.Select(mode); Build(); }, Selected: draft.Mode == mode))), compactLabels: false);
            var rows = new System.Collections.Generic.List<Control> { repeat };
            var error = new TextBlock { Text = Get("Invalid cron expression"), FontSize = 11, LineHeight = 16, Margin = new Thickness(0, 6, 0, 0) };
            error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
            var toggle = Page.Switch("TaskEnabled", "Run on Schedule", "Pick a schedule first.", RoundedIcons.Timer,
                () => draft.Enabled, () => draft.Enabled = !draft.Enabled);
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
            toggle.Click += (_, _) => Validate();
            if (draft.Mode is not (Repeat.Custom or Repeat.Daily))
            {
                bool week = draft.Mode == Repeat.Weekly, month = draft.Mode == Repeat.Monthly;
                string title = Get(week ? "Days of Week" : month ? "Day of Month" : "On");
                string text = draft.Mode switch
                {
                    Repeat.Weekly => string.Join(", ", draft.Days.Select(day => CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[day])),
                    Repeat.Monthly => Get("Day %1$d").Replace("%1$d", draft.Date.Day.ToString()),
                    Repeat.Yearly => draft.Date.ToString("M"),
                    _ => draft.Date.ToString("D")
                };
                rows.Add(Page.Row("TaskOn", title, text, RoundedIcons.CalendarMonth, async () =>
                {
                    if (week)
                    {
                        if (await TaskWeekdaysAsync(draft.Days) is not { } days) return;
                        draft.Days = days;
                    }
                    else if (month)
                    {
                        var days = Enumerable.Range(1, 31).Select(day => new TaskOption(day.ToString(), Get("Day %1$d").Replace("%1$d", day.ToString())));
                        if (await TaskOptionsAsync("Day of Month", days, draft.Date.Day.ToString(), picker: true) is not { } picked) return;
                        draft.Date = new DateOnly(2000, 1, int.Parse(picked));
                    }
                    else
                    {
                        if (await TaskDatePickerAsync(draft.Date, draft.Mode == Repeat.Yearly) is not { } date) return;
                        draft.Date = date;
                    }
                    Build();
                }, compactLabels: false));
            }
            if (draft.Mode == Repeat.Custom)
            {
                var field = cronInput = ManagementInput("TaskCron", draft.Expression);
                field.FontSize = 13;
                field.PlaceholderText = Get("min hour day month weekday");
                field.TextChanging += (_, _) => { draft.Expression = field.Text ?? ""; Validate(); };
                var fields = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Children = { field, error } };
                rows.Add(Page.IconFieldRow("TaskCronField", RoundedIcons.Code, Get("Custom (cron)"), fields));
            }
            else
            {
                rows.Add(Page.Row("TaskAt", Get("At"), draft.Time.ToString("HH:mm"), RoundedIcons.Schedule, async () =>
                {
                    if (await TaskTimePickerAsync(draft.Time) is not { } time) return;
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
