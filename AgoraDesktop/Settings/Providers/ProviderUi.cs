using System.Linq;
using Avalonia.Controls;

namespace AgoraDesktop;

internal static class ProviderUi
{
    public static string SafeName(string value) => new(value.Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Returns keyboard focus to a rebuilt input (search fields re-render on every keystroke).</summary>
    public static void FocusEnd(TextBox? input)
    {
        if (input is null) return;
        input.Focus();
        int end = input.Text?.Length ?? 0;
        input.SelectionStart = end;
        input.SelectionEnd = end;
    }
}
