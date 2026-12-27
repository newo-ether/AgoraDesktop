using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal sealed record FiloControlChanges(JsonObject Settings, string? SystemPromptId = null);

public sealed partial class DesktopRuntime
{
    // Stage only this draft's overrides. Both the native estimate and first request
    // use the normal prompt compiler, tool inventory and per-chat budget.
    private async Task<T> WithFiloDraftAsync<T>(string id, FiloControlChanges? initial, Func<Task<T>> action)
    {
        bool controls = initial is { Settings.Count: > 0 };
        string? prompt = initial?.SystemPromptId;
        if (controls && !draftControls.TryAdd(id, initial!.Settings)) throw new InvalidOperationException();
        try
        {
            if (string.IsNullOrEmpty(prompt)) return await action().ConfigureAwait(false);
            if (!draftSystemPrompts.TryAdd(id, prompt)) throw new InvalidOperationException();
            try { return await action().ConfigureAwait(false); }
            finally { draftSystemPrompts.TryRemove(new(id, prompt)); }
        }
        finally
        {
            if (controls) draftControls.TryRemove(new(id, initial!.Settings));
        }
    }

    internal async Task<object> FiloComposerPreviewAsync(OpenAiChatConfiguration config, bool draft,
        JsonElement command, CancellationToken token)
    {
        var prompts = ReadSystemPrompts().Where(item => !BlockedPrompts.Contains(item.Id))
            .Select(item => new { item.Id, item.Title }).ToArray();
        var settings = Settings.Read().Element;
        var active = settings.TryGetProperty("activeSystemPromptId", out var global) ? global.GetString() : null;
        ContextUsage? sample = null;
        // A deleted or conflicted prompt must remain replaceable. Return the current
        // catalog with no estimate. Sending still validates the exact selection.
        bool stalePrompt = command.TryGetProperty("composer", out var controls) &&
            controls.TryGetProperty("systemPromptId", out var selected) &&
            selected.GetString() is { Length: > 0 } promptId && !prompts.Any(p => p.Id == promptId);
        if (draft && !stalePrompt)
        {
            string id = Guid.NewGuid().ToString("N");
            var changes = FiloControlPatch(id, config, command, draft: true);
            sample = await WithFiloDraftAsync(id, changes, () => EstimateContextAsync(id, config, token));
        }
        return new
        {
            model = config.Model, prompts, activeSystemPromptId = active,
            contextWindow = sample?.TokenBudget, contextTokens = sample?.EstimatedTokens,
            contextBreakdown = sample == null ? null : new
            {
                sample.SystemTokens, sample.ToolTokens, sample.MessageTokens,
                sample.CompactEnabled, sample.CompactThresholdPercent
            }
        };
    }
}
