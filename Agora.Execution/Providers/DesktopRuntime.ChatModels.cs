using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ChatModelChoice(DesktopModelReference Reference, string Label);
public sealed record ChatModelState(IReadOnlyList<ChatModelChoice> Choices, ChatModelChoice? Selected,
    OpenAiChatConfiguration? Configuration);

public sealed partial class DesktopRuntime
{
    public DesktopModelNames ReadModelNames()
    {
        var root = ProviderRoot();
        return new DesktopModelNames(root, Providers(root));
    }

    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false) =>
        ReadChatProjection(modelId, webSelector, static (_, state) => state);

    private T ReadChatProjection<T>(string? modelId, bool webSelector,
        Func<ProviderCatalogSnapshot, ChatModelState, T> project) =>
        providerKeys.ReadPublished(Settings, root =>
        {
            var snapshot = Catalog(root);
            var state = snapshot.Chats(modelId, webSelector);
            return (snapshot, state, result: project(snapshot, state));
        }, (_, value) =>
        {
            if (!value.snapshot.AccountsCurrent) return false;
            if (value.state.Configuration is { } configuration)
                bindings.Track(value.state.Selected!.Reference.Provider, configuration);
            return true;
        }).result;

    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        ChangeConversationModelAsync(conversation, model, selecting: true, _ => () =>
        {
            Store.SetConversationModel(conversation.Id, conversation.ModelId, model.Prefixed,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        });

    // Resolve the system credential and tool inventory off the UI thread and
    // outside the mailbox. Only the conditional store mutation and binding
    // publication run in the mailbox. A failed compare has no effects to undo.
    private async Task ChangeConversationModelAsync(StoredConversation conversation, DesktopModelReference model,
        bool selecting, Func<OpenAiChatConfiguration, Func<bool>> prepare,
        CancellationToken token = default, Action? checkOwner = null)
    {
        var mailbox = Host.OpenConversation(conversation.Id);
        long connection;
        AccountBinding? account;
        lock (automationGate)
        {
            connection = providerRevisions.GetValueOrDefault(model.Provider).Connection;
            account = BindAccount(model.Provider);
        }

        static InvalidOperationException Changed() => new("This model is no longer available.");
        void CheckConnection()
        {
            if (Volatile.Read(ref exiting) != 0 ||
                providerRevisions.GetValueOrDefault(model.Provider).Connection != connection ||
                account?.Current == false) throw Changed();
        }

        // A conflicting settings change may require rebuilding a tool patch.
        // Reuse a key only within this invocation, for the same published
        // provider and key selection. An explicit refresh retires it too.
        DesktopProviderInfo? source = null;
        (object? Publication, JsonNode? Keys, string? Key) credential = default;
        while (true)
        {
            var prepared = await Task.Run(() =>
            {
                checkOwner?.Invoke();
                object publication;
                lock (automationGate)
                {
                    CheckConnection();
                    publication = providerKeys.Publication;
                }
                var document = Settings.Read();
                var root = JsonNode.Parse(document.Json)!.AsObject();
                var providers = Providers(root);
                var current = providers.FirstOrDefault(p => p.Name == model.Provider) ?? throw Changed();
                source ??= current;
                if (current with { Models = source.Models } != source) throw Changed();
                var keys = (root["providerKeys"] as JsonObject)?[model.Provider];
                if (credential.Publication != null && !JsonNode.DeepEquals(keys, credential.Keys)) throw Changed();
                string? Key(string provider)
                {
                    if (credential.Publication != publication)
                        credential = (publication, keys, ActiveKey(root, provider));
                    return credential.Key;
                }
                var catalog = new ProviderCatalogSnapshot(root, providers, Key, BindAccount);
                var config = catalog.Resolve(model, qualified: true) ?? throw Changed();
                if (config.AccountTransport != null && account == null) throw Changed();
                var selection = selecting ? new TaskProviderMap(root).Select(model.Prefixed) : default;
                var commit = prepare(config);
                // Observe any file replacement during a keyring prompt. The
                // mailbox checks only the in-memory document identity.
                _ = Settings.Read();
                checkOwner?.Invoke();
                return (document, config, selection, commit, publication);
            }, token).ConfigureAwait(false);

            if (await mailbox.InvokeAsync(() =>
            {
                lock (automationGate)
                {
                    token.ThrowIfCancellationRequested();
                    CheckConnection();
                    if (prepared.publication != providerKeys.Publication ||
                        !Settings.IsCurrent(prepared.document) || !prepared.commit()) return false;
                    if (selecting) bindings.Select(conversation.Id, prepared.selection, prepared.config);
                    return true;
                }
            }, token).ConfigureAwait(false)) return;
        }
    }
}
