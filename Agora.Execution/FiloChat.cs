using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed record FiloSendRequest(string Id, string Text, string Client,
    OpenAiChatConfiguration Model, bool Existing, FiloControlChanges? Initial = null, FiloUploads? Files = null);

internal delegate Task<SendReceipt> FiloAdmission(string id, JsonObjectPayload input,
    OpenAiChatConfiguration configuration, CancellationToken token, RemoteInputIdentity remote);

internal sealed class FiloChat(FiloModels models, ChatControls controls, SqliteConversationStore store,
    ChatModelChanges chatModels, CancellationToken stopping, Func<FiloInput> inputFactory, FiloAdmission admit)
{
    internal FiloModels Models { get; } = models;

    internal Task PatchControlsAsync(StoredConversation chat, DesktopModelReference model, JsonElement command,
        CancellationToken token, Action checkOwner)
    {
        bool selecting = command.TryGetProperty("model", out _);
        if (command.TryGetProperty("composer", out _) && selecting)
            throw new InvalidOperationException("Select the model before changing conversation controls.");
        return chatModels.ChangeConversationModelAsync(chat, model, selecting, config =>
        {
            var current = store.ReadConversationSettings(chat.Id) ?? throw new InvalidOperationException();
            var (patch, prompt) = Models.Patch(chat.Id, config, command, draft: false, current);
            if (!selecting && patch.Count == 0 && prompt == null) throw new InvalidOperationException();
            return () =>
            {
                stopping.ThrowIfCancellationRequested();
                return store.PatchConversationSettings(chat.Id, patch, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    requireIdle: patch.ContainsKey("contextWindow"), expected: chat, expectedSettings: current,
                    model: selecting ? model.Prefixed : null, systemPromptId: prompt);
            };
        }, token, checkOwner);
    }

    internal async Task<SendReceipt> SendAsync(FiloSendRequest request, CancellationToken token, Func<bool>? stillEnabled = null)
    {
        var (id, text, client, config, existing, initial, files) = request;
        if (files == null) ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (existing && initial != null) throw new InvalidOperationException();
        return await controls.WithDraftAsync(id, initial?.Settings, initial?.SystemPromptId, SendDraftAsync);
        async Task<SendReceipt> SendDraftAsync()
        {
            using var draft = inputFactory();
            var input = await draft.PrepareAsync(id, config, files, text, token);
            token.ThrowIfCancellationRequested();
            // Recheck the installation after potentially slow media preparation.
            // The mailbox only needs the lifetime token, never a filesystem lookup.
            if (stillEnabled != null && !stillEnabled()) throw new UnauthorizedAccessException();
            stopping.ThrowIfCancellationRequested();
            var receipt = await admit(id, input, config, token, new(client, existing));
            if (receipt.Queued)
            {
                if (!existing || string.IsNullOrEmpty(receipt.QueueId)) throw new InvalidOperationException();
            }
            else await ExecutionRun.RequireAdmissionAsync(receipt.Run);
            return receipt;
        }
    }
}
