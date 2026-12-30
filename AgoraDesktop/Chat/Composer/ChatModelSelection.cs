using System;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

// One selection epoch and one catalog request must both match before publishing a model.
// A committed write may outlive the page. Its continuation must not refresh a new visit.
internal sealed class ChatModelSelection(
    Func<Task> restored, Func<string?, Task<ChatModelState>> read,
    Func<StoredConversation, DesktopModelReference, Task> save, Func<Task> ReloadAsync,
    Func<long> visit, Func<bool> closed, Func<bool> blocked, Action<string?> showModel,
    Action UpdateCommands, Action RefreshContextUsage,
    Action RefreshMountedMessageCommands, Action<string> Notice)
{
    private long _modelRequest;
    internal ChatModelState State { get; private set; } = new([], null, null);
    internal string? Draft { get; set; }
    internal string? Presented { get; private set; }
    internal bool Selecting { get; private set; }

    internal void ProviderModelsChanged(string? previous, string? current, string? stored)
    {
        if (closed()) return;
        if (previous != null && Draft == previous) Draft = current;
        _ = LoadChatModelAsync(stored ?? Draft);
    }

    internal async Task<bool> LoadChatModelAsync(string? id, bool menu = false)
    {
        if (closed()) return false;
        long request = ++_modelRequest, epoch = visit();
        bool Current() => request == _modelRequest && epoch == visit() && !closed();
        Presented = id;
        bool hadConfiguration = State.Configuration != null;
        showModel(null);
        if (!menu)
        {
            // Never offer Send with a configuration belonging to the previous selection.
            State = new([], null, null);
            UpdateCommands();
        }
        try
        {
            await restored();
            if (!Current()) return false;
            var state = await read(id);
            if (!Current()) return false;
            State = state;
        }
        catch (Exception error)
        {
            if (!Current()) return false;
            State = new([], null, null);
            Notice(UiText.Detail(UiText.Get("Could not load models"), error.GetType().Name));
        }
        showModel(State.Selected?.Label ?? UiText.Get(State.Choices.Count > 0 ? "Select Model" : "No model selected"));
        UpdateCommands();
        RefreshContextUsage();
        if (!menu || hadConfiguration != (State.Configuration != null)) RefreshMountedMessageCommands();
        return Current();
    }

    internal async Task SelectChatModelAsync(long epoch, StoredConversation? owner, DesktopModelReference model)
    {
        if (closed() || epoch != visit() || blocked() || Selecting) return;
        Selecting = true;
        UpdateCommands();
        try
        {
            if (owner is null)
            {
                Draft = model.Prefixed;
                await LoadChatModelAsync(Draft);
                return;
            }
            await save(owner, model);
            if (!closed() && epoch == visit()) await ReloadAsync();
            if (!closed() && epoch == visit()) RefreshContextUsage();
        }
        catch (Exception error) { if (!closed() && epoch == visit()) Notice(error.Message); }
        finally { Selecting = false; if (!closed()) UpdateCommands(); }
    }
}
