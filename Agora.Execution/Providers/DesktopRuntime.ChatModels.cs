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
        }, value =>
        {
            if (!value.snapshot.AccountsCurrent) return false;
            if (value.state.Configuration is { } configuration)
                bindings.Track(value.state.Selected!.Reference.Provider, configuration);
            return true;
        }).result;

    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        Host.OpenConversation(conversation.Id).InvokeAsync(() =>
        {
            lock (automationGate)
            {
                var root = ProviderRoot();
                if (Catalog(root).Resolve(model, qualified: true) is not { } config)
                    throw new InvalidOperationException("This model is no longer available.");
                var selection = new TaskProviderMap(root).Select(model.Prefixed);
                Store.SetConversationModel(conversation.Id, conversation.ModelId, model.Prefixed,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                bindings.Select(conversation.Id, selection, config);
                return true;
            }
        });
}
