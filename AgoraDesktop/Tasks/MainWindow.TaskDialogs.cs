using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed record TaskOption(string Id, string Label, string? Description = null);

    private async Task<string?> TaskOptionsAsync(string title, IEnumerable<TaskOption> options, string selected, bool confirm = false, bool picker = false)
    {
        var dialog = new WebPageDialog(Get(title), ReducedMotion, scaleFromCenter: picker);
        var list = new StackPanel();
        var viewport = new ScrollViewer { Content = list, MaxHeight = Math.Max(120, ClientSize.Height - 260),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Button? focus = null;
        foreach (var option in options)
        {
            var radio = new RadioButton { GroupName = "TaskChoice", IsChecked = selected == option.Id, IsHitTestVisible = false,
                Focusable = false, VerticalAlignment = VerticalAlignment.Center, Width = 48, Padding = new Thickness(14, 0) };
            var caption = new TextBlock { Text = option.Label, FontSize = 16, LineHeight = 23, LetterSpacing = .5,
                FontWeight = selected == option.Id ? FontWeight.Bold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
            var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { caption } };
            if (option.Description is { } description)
            {
                var provider = new TextBlock { Text = description, FontSize = 11, LineHeight = 16, LetterSpacing = .4, Opacity = .7 };
                provider.Bind(TextBlock.ForegroundProperty, provider.GetResourceObservable("Muted"));
                labels.Children.Add(provider);
            }
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("48,16,*"), Children = { radio, labels } };
            Grid.SetColumn(labels, 2);
            var row = new Button { Name = "TaskChoice" + list.Children.Count, Tag = option.Id, Content = grid, Classes = { "preview" },
                Padding = new Thickness(16, option.Description is null ? 12 : 16), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(row, option.Label);
            if (selected == option.Id) focus = row;
            row.Click += (_, _) =>
            {
                selected = option.Id;
                radio.IsChecked = true;
                if (!confirm) dialog.Dismiss(option.Id);
            };
            radio.IsCheckedChanged += (_, _) => caption.FontWeight = radio.IsChecked == true ? FontWeight.Bold : FontWeight.Normal;
            list.Children.Add(row);
        }
        dialog.Section.Children.Add(viewport);
        var cancel = PageDialogAction(confirm ? "Cancel" : "Close", "CloseTaskChoice");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(cancel);
        if (confirm)
        {
            var save = PageDialogAction("Save", "SaveTaskChoice");
            save.Click += (_, _) => dialog.Dismiss(selected);
            dialog.Footer.Children.Add(save);
        }
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, focus ?? cancel);
    }

    private async Task<bool> TaskFieldDialogAsync(string title, Control field, Func<bool>? valid = null, string action = "OK", bool picker = false)
    {
        var dialog = new WebPageDialog(Get(title), ReducedMotion, scaleFromCenter: picker);
        var cancel = PageDialogAction("Cancel", "CancelTaskField");
        var save = PageDialogAction(action, "SaveTaskField");
        void Validate() => save.IsEnabled = valid?.Invoke() ?? true;
        field.AddHandler(TextBox.TextChangedEvent, (_, _) => Validate());
        field.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) => Validate());
        Validate();
        cancel.Click += (_, _) => dialog.Dismiss();
        save.Click += (_, _) => { Validate(); if (save.IsEnabled) dialog.Dismiss("save"); };
        dialog.Section.Children.Add(field);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        return await OpenPageDialogAsync(dialog, field is TextBox ? field : dialog) == "save";
    }

    private async Task<int[]?> TaskWeekdaysAsync(int[] selected)
    {
        var list = new StackPanel();
        var names = CultureInfo.CurrentCulture.DateTimeFormat.DayNames;
        for (int i = 0; i < 7; i++)
        {
            var check = new CheckBox { Name = "TaskDay" + i, Tag = i, IsChecked = selected.Contains(i),
                Content = names[i], MinHeight = 48, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
            list.Children.Add(check);
        }
        int[] Days() => list.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (int)box.Tag!).ToArray();
        var scroll = new ScrollViewer { MaxHeight = Math.Max(120, ClientSize.Height - 260), Content = list };
        return await TaskFieldDialogAsync("Days of Week", scroll, () => Days().Length > 0, picker: true) ? Days() : null;
    }
}
