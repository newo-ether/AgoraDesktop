using System;
using Agora.Execution;
using Avalonia.Controls;

namespace AgoraDesktop;

// A hidden, unfocused field only contains a placeholder. Explicit reveal
// and keyboard editing use the currently selected account's edit handle.
internal sealed class CredentialField
{
    private readonly TextBox input;
    private readonly ISettingsSurface surface;
    private readonly DesktopSettingsPage page;
    private readonly string? hint;
    private ICredentialEdit? edit;
    private bool loading;

    public CredentialField(TextBox input, ISettingsSurface surface, DesktopSettingsPage page)
    {
        this.input = input;
        this.surface = surface;
        this.page = page;
        hint = input.PlaceholderText;
        input.IsUndoEnabled = false;
        input.GotFocus += (_, _) => Reveal();
        input.LostFocus += (_, _) => { if (input.PasswordChar != '\0') Hide(); };
        input.PropertyChanged += (_, change) =>
        {
            if (loading || change.Property != TextBox.PasswordCharProperty) return;
            if (input.PasswordChar == '\0') Reveal();
            else if (!input.IsFocused) Hide();
        };
        input.TextChanging += (_, _) =>
        {
            if (loading || !input.IsLoaded || !surface.IsCurrent(page) || edit == null) return;
            try
            {
                if (!edit.TrySave(input.Text ?? "")) Reset(null);
                else input.PlaceholderText = hint;
            }
            catch (Exception error) { Reset(null, error); }
        };
        input.DetachedFromVisualTree += (_, _) =>
        {
            edit?.Dispose();
            edit = null;
            Hide();
        };
    }

    public void Bind(Func<ICredentialEdit?> open)
    {
        try { Reset(open()); }
        catch (Exception error) { Reset(null, error); }
    }

    private void Reset(ICredentialEdit? handle, Exception? error = null)
    {
        edit?.Dispose();
        edit = handle;
        input.IsEnabled = handle != null;
        Hide();
        if (handle == null && surface.IsCurrent(page))
            surface.Notice(error?.Message ?? UiText.Get("Failed to submit. Please try again."));
    }

    private void Hide()
    {
        loading = true;
        try
        {
            input.PasswordChar = '\u2022';
            input.Text = "";
            input.PlaceholderText = edit?.HasValue == true ? "••••••••" : hint;
        }
        finally { loading = false; }
    }

    private void Reveal()
    {
        if (loading || !input.IsLoaded || !surface.IsCurrent(page) || edit == null) return;
        loading = true;
        try
        {
            if (edit.Reveal() is { } value) input.Text = value;
            else Reset(null);
        }
        catch (Exception error) { Reset(null, error); }
        finally { loading = false; }
    }
}
