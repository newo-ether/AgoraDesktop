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
    private long _modelRequest;

    private void ProviderModelsChanged(string? previous, string? current)
    {
        if (_windowClosed || _closingRuntime) return;
        if (previous != null && _newChatModel == previous) _newChatModel = current;
        RefreshChatModel(_graph?.Conversation.ModelId ?? _newChatModel);
    }

    private void RefreshChatModel(string? id) => _ = LoadChatModelAsync(id);

    private async Task<bool> LoadChatModelAsync(string? id, bool menu = false)
    {
        if (_windowClosed || _closingRuntime) return false;
        long request = ++_modelRequest, epoch = _selectionEpoch;
        bool Current() => request == _modelRequest && epoch == _selectionEpoch && !_windowClosed && !_closingRuntime;
        _presentedModel = id;
        bool hadConfiguration = _configuration != null;
        ToolsButton.IsEnabled = false;
        if (!menu)
        {
            // Never offer Send with a configuration belonging to the previous selection.
            _chatModels = new([], null, null);
            UpdateCommands();
        }
        try
        {
            await _providerRestore;
            if (!Current()) return false;
            var state = await _providerSession.Sync.ReadAsync(() => _runtime.ReadChatModels(id, webSelector: true));
            if (!Current()) return false;
            _chatModels = state;
        }
        catch (Exception error)
        {
            if (!Current()) return false;
            _chatModels = new([], null, null);
            Notice(UiText.Detail(UiText.Get("Could not load models"), error.GetType().Name));
        }
        ModelSlot.ShowLabel(_chatModels.Selected?.Label ?? UiText.Get(_chatModels.Choices.Count > 0 ? "Select Model" : "No model selected"), ReducedMotion);
        ToolsButton.IsEnabled = true;
        UpdateCommands();
        RefreshContextUsage();
        if (!menu || hadConfiguration != (_configuration != null)) RefreshMountedMessageCommands();
        return Current();
    }

    private async void ShowChatModels(object? sender, RoutedEventArgs e)
    {
        if (_selectingModel || ConversationSwitching || ComposerLocked || _loadingConversation) return;
        var owner = _graph?.Conversation;
        var overlay = ActiveOverlay;
        long epoch = _selectionEpoch;
        if (!await LoadChatModelAsync(owner?.ModelId ?? _newChatModel, menu: true) ||
            _selectingModel || ConversationSwitching || ComposerLocked || _loadingConversation ||
            ActiveOverlay is { } active && active != overlay || _moreMenu != null) return;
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
        if (_windowClosed || _closingRuntime || epoch != _selectionEpoch || ConversationSwitching || ComposerLocked || _selectingModel) return;
        _selectingModel = true;
        UpdateCommands();
        try
        {
            if (owner is null)
            {
                _newChatModel = model.Prefixed;
                await LoadChatModelAsync(_newChatModel);
                return;
            }
            await _settingsWrites.RunAsync(() => _runtime.SelectConversationModelAsync(owner, model));
            if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) await ReloadAsync();
            if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) RefreshContextUsage();
        }
        catch (Exception error) { if (!_closingRuntime && !_windowClosed && epoch == _selectionEpoch) Notice(error.Message); }
        finally { _selectingModel = false; if (!_closingRuntime && !_windowClosed) UpdateCommands(); }
    }
}
