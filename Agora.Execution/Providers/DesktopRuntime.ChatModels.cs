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

    public ChatModelState ReadChatModels(string? modelId, bool webSelector = false)
    {
        lock (automationGate)
        {
            var result = Catalog(ProviderRoot()).Chats(modelId, webSelector);
            if (result.Configuration is { } configuration)
                bindings.Track(result.Selected!.Reference.Provider, configuration);
            return result;
        }
    }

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
