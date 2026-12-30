using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal sealed class ChatModelChanges(ProviderPublication state, RuntimeHost host, SqliteConversationStore store)
{
    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        ChangeConversationModelAsync(conversation, model, selecting: true, _ => () =>
        {
            store.SetConversationModel(conversation.Id, conversation.ModelId, model.Prefixed,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        });

    // Resolve the system credential and tool inventory off the UI thread and
    // outside the mailbox. Only the conditional store mutation and binding
    // publication run in the mailbox. A failed compare has no effects to undo.
    internal async Task ChangeConversationModelAsync(StoredConversation conversation, DesktopModelReference model,
        bool selecting, Func<OpenAiChatConfiguration, Func<bool>> prepare,
        CancellationToken token = default, Action? checkOwner = null)
    {
        var mailbox = host.OpenConversation(conversation.Id);
        long connection;
        AccountBinding? account;
        lock (state.Gate)
        {
            connection = state.Revision(model.Provider).Connection;
            account = state.BindAccount(model.Provider);
        }

        static InvalidOperationException Changed() => new("This model is no longer available.");
        void CheckConnection()
        {
            if (state.Stopping ||
                state.Revision(model.Provider).Connection != connection ||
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
                lock (state.Gate)
                {
                    CheckConnection();
                    publication = state.Keys.Publication;
                }
                var document = state.Settings.Read();
                var root = JsonNode.Parse(document.Json)!.AsObject();
                var providers = ProviderCatalogJson.Read(root);
                var current = providers.FirstOrDefault(p => p.Name == model.Provider) ?? throw Changed();
                source ??= current;
                if (current with { Models = source.Models } != source) throw Changed();
                var keys = (root["providerKeys"] as JsonObject)?[model.Provider];
                if (credential.Publication != null && !JsonNode.DeepEquals(keys, credential.Keys)) throw Changed();
                string? Key(string provider)
                {
                    if (credential.Publication != publication)
                        credential = (publication, keys, state.Keys.Active(root, provider));
                    return credential.Key;
                }
                var catalog = new ProviderCatalogSnapshot(root, providers, Key, state.BindAccount);
                var config = catalog.Resolve(model, qualified: true) ?? throw Changed();
                if (config.AccountTransport != null && account == null) throw Changed();
                var selection = selecting ? new TaskProviderMap(root).Select(model.Prefixed) : default;
                var commit = prepare(config);
                // Observe any file replacement during a keyring prompt. The
                // mailbox checks only the in-memory document identity.
                _ = state.Settings.Read();
                checkOwner?.Invoke();
                return (document, config, selection, commit, publication);
            }, token).ConfigureAwait(false);

            if (await mailbox.InvokeAsync(() =>
            {
                lock (state.Gate)
                {
                    token.ThrowIfCancellationRequested();
                    CheckConnection();
                    if (prepared.publication != state.Keys.Publication ||
                        !state.Settings.IsCurrent(prepared.document) || !prepared.commit()) return false;
                    if (selecting) state.Bindings.Select(conversation.Id, prepared.selection, prepared.config);
                    return true;
                }
            }, token).ConfigureAwait(false)) return;
        }
    }
}
