using System;
using Agora.Storage;

namespace AgoraDesktop;

internal static class SettingsChanges
{
    // Use the editor's existing error path for a concurrent replacement,
    // including retaining drafts where the editor supports retry.
    public static void Save<T>(this SettingValue<T> field, T expected, T next)
    {
        if (!field.TrySet(expected, next))
            throw new InvalidOperationException(UiText.Get("Failed to submit. Please try again."));
    }
}
