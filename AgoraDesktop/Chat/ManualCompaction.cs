using Agora.Execution;
using Agora.Storage;
using Avalonia.Controls;
using System;
using System.Threading.Tasks;

namespace AgoraDesktop;

// Capture a visit before showing the dialog. The runtime owns accepted work after navigation.
internal sealed class ManualCompaction(
    ISettingsSurface surface, Panel shell, IContextSettings settings, Func<long> visit,
    Func<string, long, bool> CurrentPage, Func<bool> hasMessages, Func<Task> ReloadAsync,
    Func<OpenAiChatConfiguration, string?, bool, OpenAiChatConfiguration> resolve,
    Action<string, int, bool, string?> save,
    Func<string, ManualCompaction.CompactOptions, StoredMessage?, Task<ExecutionRun?>> start)
{
    internal sealed record CompactOptions(OpenAiChatConfiguration Configuration, int Retain, string Prompt, bool Preserve);

    internal async Task ConfigureAsync(string id, OpenAiChatConfiguration? model)
    {
        if (model is not { } configuration || surface.DialogOpen || surface.Closing) return;
        var epoch = visit();
        CompactOptions? options = null;
        var dialog = new CompactDialog(surface, shell, settings, configuration.Model, choice =>
        {
            if (!CurrentPage(id, epoch)) return;
            var selected = resolve(configuration, choice.Model, choice.PreserveSystemPrompt);
            save(choice.Prompt, choice.RetainCount, choice.PreserveSystemPrompt,
                choice.Model == configuration.Model ? null : choice.Model);
            options = new CompactOptions(selected, choice.RetainCount, choice.Prompt, choice.PreserveSystemPrompt);
        });
        if (await surface.ShowAsync(dialog, null) == "compact" && options != null && CurrentPage(id, epoch))
            await RunCompactAsync(id, options);
    }

    private async Task RunCompactAsync(string id, CompactOptions options, StoredMessage? replace = null)
    {
        var epoch = visit();
        bool Current() => CurrentPage(id, epoch);
        if (!Current()) return;
        try
        {
            var run = await Task.Run(() => start(id, options, replace));
            if (run is null)
            {
                if (!Current()) return;
                var hasHistory = hasMessages();
                surface.Notice(UiText.Get(hasHistory ? "Wait for the current generation to finish" : "Open a conversation first"));
                return;
            }
            if (Current()) await ReloadAsync();
            var result = await run.Completion;
            if (!Current()) return;
            if (!result.Persisted) surface.Notice(UiText.Get("Compact could not be saved. Recovery is required."));
            await ReloadAsync();
        }
        catch (CompactCapacityException error) { if (Current()) surface.Notice(error.Message); }
        catch (Exception error) { if (Current()) surface.Notice(UiText.Detail(UiText.Get("Compact failed"), error.GetType().Name)); }
    }

    internal async Task RecompactAsync(StoredMessage row, OpenAiChatConfiguration? current)
    {
        if (current is not { } configuration) return;
        var options = settings.ReadContextOptions();
        var model = options.Model ?? configuration.Model;
        bool preserve = options.PreserveSystemPrompt;
        OpenAiChatConfiguration selected;
        try { selected = resolve(configuration, model, preserve); }
        catch (InvalidOperationException error) { surface.Notice(UiText.Get(error.Message)); return; }
        await RunCompactAsync(row.ConversationId, new CompactOptions(selected, options.RetainCount,
            options.Prompt, preserve), row);
    }
}
