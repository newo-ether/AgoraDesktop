using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Interactivity;

namespace AgoraDesktop;

public partial class MainWindow
{
    private ChatModelState _chatModels = new([], null, null);
    private string? _newChatModel, _presentedModel;
    private bool _selectingModel;

    private void ProviderModelsChanged(string? previous, string? current)
    {
        if (previous != null && _newChatModel == previous) _newChatModel = current;
        RefreshChatModel(_graph?.Conversation.ModelId ?? _newChatModel);
        RefreshContextUsage();
        UpdateCommands();
    }

    private void RefreshChatModel(string? id)
    {
        _presentedModel = id;
        try { _chatModels = _runtime.ReadChatModels(id, webSelector: true); }
        catch (Exception error)
        {
            _chatModels = new([], null, null);
            Notice(UiText.Detail(UiText.Get("Could not load models"), error.GetType().Name));
        }
        ModelSlot.ShowLabel(_chatModels.Selected?.Label ?? UiText.Get(_chatModels.Choices.Count > 0 ? "Select Model" : "No model selected"), ReducedMotion);
    }

    private void ShowChatModels(object? sender, RoutedEventArgs e)
    {
        if (_selectingModel || ConversationSwitching || ComposerLocked || _loadingConversation) return;
        var owner = _graph?.Conversation;
        long epoch = _selectionEpoch;
        RefreshChatModel(owner?.ModelId ?? _newChatModel);
        var names = _runtime.ReadModelNames();
        var entries = _chatModels.Choices
            .Select((choice, index) => MaterialModelChoice.MenuItem(names, choice.Reference.Prefixed, "ChatModel" + index,
                async () => await SelectChatModelAsync(epoch, owner, choice.Reference),
                selected: choice == _chatModels.Selected)).ToList();
        if (entries.Count == 0) entries.Add(new("NoChatModels", UiText.Get("No models added"), "", () => { }, false));
        OpenMessageMenu(ModelButton, entries, above: true);
    }

    private async Task SelectChatModelAsync(long epoch, StoredConversation? owner, DesktopModelReference model)
    {
        if (epoch != _selectionEpoch || ConversationSwitching || ComposerLocked || _selectingModel) return;
        _selectingModel = true;
        UpdateCommands();
        try
        {
            if (owner is null)
            {
                _newChatModel = model.Prefixed;
                RefreshChatModel(_newChatModel);
            }
            else
            {
                await _runtime.SelectConversationModelAsync(owner, model);
                if (epoch == _selectionEpoch) await ReloadAsync();
            }
            if (epoch == _selectionEpoch) RefreshContextUsage();
        }
        catch (Exception error) { Notice(error.Message); }
        finally { _selectingModel = false; UpdateCommands(); }
    }
}
