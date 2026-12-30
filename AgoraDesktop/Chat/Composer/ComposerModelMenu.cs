using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Controls;

namespace AgoraDesktop;

internal sealed class ComposerModelMenu(
    Func<ComposerMenuState> current, ChatModelSelection models, PageMenus menus,
    Func<Control?> overlay, Func<DesktopModelNames> readNames)
{
    internal async Task ShowAsync(Control anchor)
    {
        var page = current();
        if (models.Selecting || page.Blocked) return;
        var previous = overlay();
        if (!await models.LoadChatModelAsync(page.Owner?.ModelId ?? models.Draft, menu: true) ||
            models.Selecting || current().Blocked || overlay() is { } active && active != previous ||
            menus.Current != null) return;
        var names = readNames();
        var entries = models.State.Choices
            .Select((choice, index) => MaterialModelChoice.MenuItem(names, choice.Reference.Prefixed, "ChatModel" + index,
                async () => await models.SelectChatModelAsync(page.Epoch, page.Owner, choice.Reference),
                selected: choice == models.State.Selected)).ToList();
        if (entries.Count == 0) entries.Add(new("NoChatModels", UiText.Get("No models added"), "", () => { }, false));
        menus.Open(anchor, entries, above: true);
    }
}
