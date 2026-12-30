using System.Text.Json;
using Agora.Runtime;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ChatAdmission(RuntimeHost host, OpenAiChatGeneration generation, ChatRequestFactory requests,
    ModelCatalogOperations models, ContextPreparation context, CancellationToken stopping, Action countMessage)
{
    internal PreparedGuidance PrepareBranchInput(DirectSendRequest request, OpenAiChatConfiguration configuration) =>
        requests.Prepare(generation, request, configuration);

    public Task<ExecutionRun?> SendAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        string? parentMessageId = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var request = requests.BuildRequest(conversationId, new JsonObjectPayload(JsonSerializer.Serialize(new { text })), configuration, parentMessageId);
        return requests.SendAsync(generation, host.OpenConversation(conversationId), request, configuration, token);
    }

    public Task<SendReceipt> SendOrQueueAsync(string conversationId, string text, OpenAiChatConfiguration configuration,
        CancellationToken token = default) => SendInputOrQueueAsync(conversationId,
            new JsonObjectPayload(JsonSerializer.Serialize(new { text })), configuration, token);

    public Task<SendReceipt> SendInputOrQueueAsync(string conversationId, JsonObjectPayload input, OpenAiChatConfiguration configuration,
        CancellationToken token = default)
    {
        UserInputPayload.Validate(input);
        return SendChatInputAsync(conversationId, input, configuration, null, token);
    }

    internal async Task<SendReceipt> SendChatInputAsync(string id, JsonObjectPayload input, OpenAiChatConfiguration selected,
        DraftConsumption? consumption, CancellationToken token, VoiceAdmission? voice = null,
        RemoteInputIdentity? remote = null)
    {
        OpenAiChatConfiguration Current() => Guidance.ResolveSelection(selected, model => models.ReadChatModels(model));

        PreparedGuidance Build(JsonObjectPayload batch, DraftConsumption? direct, IReadOnlySet<string>? denied)
        {
            var config = Current();
            var request = requests.BuildRequest(id, batch, config, null, direct);
            if (remote != null && remote.Existing != (request.NewConversation == null)) throw new InvalidOperationException();
            return requests.Prepare(generation, request, config, denied);
        }

        var receipt = await host.OpenConversation(id).SendOrQueueBatchAsync(input, Build,
            context.CompactEnabledByDefaultOrSetting ? () => context.PrepareAutomaticCompactAsync(id, Current()) : null, token,
            requiresExistingHistory: true, voice: voice, remote: remote, draft: consumption,
            admissionClosed: remote == null && consumption == null ? default : stopping,
            deniedGroups: () => requests.DisabledGroups(id)).ConfigureAwait(false);
        // Android DirectAcceptedInputEffectExecutor / QueuedGuidanceDrainExecutor: every accepted
        // user input increments the sent-message counter that gates the rating prompt.
        if (receipt.Run is not null || receipt.Queued)
        {
            // Admission has already transferred ownership. A rating preference
            // write cannot revoke a receipt or authorize another send.
            try { countMessage(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidDataException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("Message counter update failed ({0})", error.GetType().Name);
            }
        }
        return receipt;
    }

    internal string? EnqueueAgentInput(ConversationRuntime session, OpenAiChatConfiguration selected, JsonObjectPayload input,
        string? child = null, string? result = null)
    {
        var id = session.ConversationId;
        OpenAiChatConfiguration Current() => Guidance.ResolveSelection(selected, model => models.ReadChatModels(model));
        PreparedGuidance Prepare(JsonObjectPayload value, DraftConsumption? _, IReadOnlySet<string>? denied)
        {
            var config = Current();
            return requests.Prepare(generation, requests.BuildRequest(id, value, config, null), config, denied);
        }
        return session.QueueAgentInput(input, Prepare,
            context.CompactEnabledByDefaultOrSetting ? () => context.PrepareAutomaticCompactAsync(id, Current()) : null,
            child, result, requests.DisabledGroups(id));
    }
}
