using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class BackupRetentionDialog : MaterialPageDialog
{
    private static readonly int[] Presets = [1, 2, 3, 7, 14, 30];
    public TextBox Input { get; }

    public static IEnumerable<MaterialMenuItem> Choices(int current, Action<int> select, Func<Task> custom)
    {
        foreach (int count in Presets)
            yield return new MaterialMenuItem("BackupCount" + count, count.ToString(CultureInfo.InvariantCulture), "",
                () => select(count), Selected: count == current);
        yield return new MaterialMenuItem("BackupCountCustom", UiText.Get("Custom…"), "", async () => await custom(),
            Selected: !Presets.Contains(current));
    }

    public BackupRetentionDialog(int current, bool reduced, Action<int> commit) : base(UiText.Get("Maximum Backups to Keep"), reduced)
    {
        PreferredWidth = 380;
        Heading.TextWrapping = TextWrapping.Wrap;
        Input = MaterialControls.TextField("BackupCountInput", current.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetName(Input, Heading.Text);
        Input.GotFocus += (_, _) => Input.SelectAll();
        var error = new TextBlock
        {
            Name = "BackupCountError", Text = UiText.Get("Enter a positive whole number."),
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 6, 0, 0)
        };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        var cancel = MaterialControls.DialogAction("Cancel", "CancelBackupCount");
        var save = MaterialControls.DialogAction("Save", "SaveBackupCount");
        int? ReadCount()
        {
            // Match Android numeric keyboards, including Arabic and full-width decimal digits.
            int value = 0;
            foreach (char digit in Input.Text?.Trim() ?? "")
            {
                int n = CharUnicodeInfo.GetDecimalDigitValue(digit);
                if (n < 0 || value > (int.MaxValue - n) / 10) return null;
                value = value * 10 + n;
            }
            return value > 0 ? value : null;
        }
        Input.TextChanging += (_, _) =>
        {
            save.IsEnabled = ReadCount().HasValue;
            error.Text = UiText.Get("Enter a positive whole number.");
            error.IsVisible = !save.IsEnabled;
        };
        error.IsVisible = false;
        cancel.Click += (_, _) => Dismiss();
        save.Click += (_, _) =>
        {
            if (IsClosing || !save.IsLoaded || ReadCount() is not { } count) return;
            try
            {
                commit(count);
                Dismiss("save");
            }
            catch (Exception failure)
            {
                error.Text = failure.Message;
                error.IsVisible = true;
            }
        };
        Section.Children.Add(Input);
        Section.Children.Add(error);
        Footer.Children.Add(cancel);
        Footer.Children.Add(save);
        Section.Children.Add(Footer);
    }
}
