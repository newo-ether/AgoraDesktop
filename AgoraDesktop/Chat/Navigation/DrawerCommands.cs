using System;
using System.Threading.Tasks;
using Agora.Storage;

namespace AgoraDesktop;

internal sealed class DrawerCommands(
    Func<string, bool, Task<bool>> toggle, Func<StoredConversation, string, Task<bool>> rename,
    Func<StoredConversation, Task> delete, Func<string, bool> submitting, Func<string> selected,
    Action clearSelection, Func<Task> reload, Action<string> notice)
{
    internal bool Submitting(string id) => submitting(id);

    internal static bool IsPinned(StoredConversation conversation) => conversation.Payload.Element.TryGetProperty("isPinned", out var pinned) &&
        pinned.ValueKind == System.Text.Json.JsonValueKind.True;

    internal Task ToggleAsync(StoredConversation chat) => ChangeAsync(() => toggle(chat.Id, IsPinned(chat)));

    internal Task RenameAsync(StoredConversation chat, string title) => ChangeAsync(() => rename(chat, title));

    private async Task ChangeAsync(Func<Task<bool>> change)
    {
        try
        {
            if (!await change()) notice(UiText.Get("The conversation has changed. Try again."));
            await reload();
        }
        catch (Exception error) { notice(UiText.Detail(UiText.Get("Could not update conversation"), error.GetType().Name)); }
    }

    private bool Selected(string id) => selected() == id;

    internal async Task DeleteAsync(StoredConversation conversation)
    {
        if (submitting(conversation.Id)) throw new InvalidOperationException(UiText.Get("A message is being submitted into this chat."));
        await delete(conversation);
        if (Selected(conversation.Id)) clearSelection();
    }

    internal async Task DeleteAndRefreshAsync(StoredConversation conversation, Action dismiss, Func<Func<Task>, Task> cover)
    {
        async Task Apply()
        {
            await DeleteAsync(conversation);
            dismiss();
            // Clearing the selection redraws the previous catalog and can invalidate
            // an in-flight store notification. The cover only owns the transition.
            await reload();
        }
        if (Selected(conversation.Id))
            await cover(Apply);
        else
            await Apply();
    }
}
