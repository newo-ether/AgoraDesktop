using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class TaskDialogs(ISettingsSurface surface, MaterialPickers pickers)
{
    internal Task<string?> TaskModelAsync(DesktopModelNames names, IEnumerable<DesktopModelReference> models, string? selected)
    {
        var dialog = new MaterialPageDialog(Get("Model"), surface.ReducedMotion);
        var list = new StackPanel();
        Button? focus = null;
        foreach (var id in models.Select(model => model.Prefixed).Prepend(""))
        {
            var row = MaterialModelChoice.Radio(names, "TaskChoice" + list.Children.Count, id, selected == id, Get("App Default"));
            if (selected == id) focus = row;
            row.Click += (_, _) => dialog.Dismiss(id);
            list.Children.Add(row);
        }
        var cancel = MaterialModelChoice.AddList(dialog, list, "CloseTaskChoice");
        return surface.ShowAsync(dialog, focus ?? cancel);
    }

    internal sealed record TaskOption(string Id, string Label, string? Description = null);

    internal async Task<string?> TaskOptionsAsync(string title, IEnumerable<TaskOption> options, string? selected)
    {
        var dialog = new MaterialPageDialog(Get(title), surface.ReducedMotion);
        var list = new StackPanel();
        var viewport = new ScrollViewer { Content = list, MaxHeight = Math.Max(120, surface.ClientHeight - 260),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Button? focus = null;
        foreach (var option in options)
        {
            var radio = new MaterialRadioButton(compact: false) { GroupName = "TaskChoice", IsChecked = selected == option.Id, IsHitTestVisible = false,
                Focusable = false, VerticalAlignment = VerticalAlignment.Center, Width = 48, Padding = new Thickness(14, 0) };
            var labels = MaterialModelChoice.Labels(option.Label, option.Description, selected == option.Id);
            var caption = (TextBlock)labels.Children[0];
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("48,16,*"), Children = { radio, labels } };
            Grid.SetColumn(labels, 2);
            var row = new MaterialButton { Name = "TaskChoice" + list.Children.Count, Tag = option.Id, Content = grid, Padding = new Thickness(16, option.Description is null ? 12 : 16), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(row, option.Label);
            if (selected == option.Id) focus = row;
            row.Click += (_, _) =>
            {
                selected = option.Id;
                radio.IsChecked = true;
                dialog.Dismiss(option.Id);
            };
            radio.IsCheckedChanged += (_, _) => caption.FontWeight = radio.IsChecked == true ? FontWeight.Bold : FontWeight.Normal;
            list.Children.Add(row);
        }
        dialog.Section.Children.Add(viewport);
        var cancel = MaterialControls.DialogAction("Close", "CloseTaskChoice");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(cancel);
        dialog.Section.Children.Add(dialog.Footer);
        return await surface.ShowAsync(dialog, focus ?? cancel);
    }

    internal async Task<int[]?> TaskWeekdaysAsync(int[] selected)
    {
        var list = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        var names = CultureInfo.CurrentCulture.DateTimeFormat.DayNames;
        for (int i = 0; i < 7; i++)
        {
            var check = new MaterialCheckBox(compact: false) { Name = "TaskDay" + i, Tag = i, IsChecked = selected.Contains(i),
                Content = names[i], MinHeight = 48, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
            list.Children.Add(check);
        }
        int[] Days() => list.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (int)box.Tag!).ToArray();
        var scroll = new ScrollViewer { MaxHeight = Math.Max(120, surface.ClientHeight - 260), Content = list,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        int[]? chosen = null;
        return await pickers.ShowFieldDialogAsync("Days of Week", scroll,
            () => chosen = Days(), () => Days().Length > 0) ? chosen : null;
    }

    internal static SettingsConfirmation Confirm(bool reduced, string title, string message, string action, string cancelText)
    {
        var dialog = new MaterialPageDialog(Get(title), reduced);
        dialog.Section.Children.Add(new TextBlock { Text = message, FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap });
        var cancel = MaterialControls.DialogAction(cancelText, "CancelTaskAction");
        var confirm = MaterialControls.DialogAction(action, "ConfirmTaskAction");
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += (_, _) => dialog.Dismiss("confirmed");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm);
        dialog.Section.Children.Add(dialog.Footer);
        return new(dialog, cancel, "confirmed");
    }
}
