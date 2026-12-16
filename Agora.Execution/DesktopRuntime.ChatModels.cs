using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ChatModelChoice(DesktopModelReference Reference, string Label);
public sealed record ChatModelState(IReadOnlyList<ChatModelChoice> Choices, ChatModelChoice? Selected,
    OpenAiChatConfiguration? Configuration);

public sealed partial class DesktopRuntime
{
    private readonly Dictionary<string, string> qualifiedModels = new(StringComparer.Ordinal);

    public ChatModelState ReadChatModels(string? modelId)
    {
        lock (automationGate)
        {
            var root = ProviderRoot();
            var enabled = (root["enabledModels"] as JsonArray)?.OfType<JsonValue>()
                .Select(item => item.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
            var choices = new List<ChatModelChoice>();
            foreach (var provider in Providers(root))
            {
                var ids = ModelIds(root, provider);
                var models = ids.Where(id => enabled.Contains(provider.Name + ":" + id))
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
                if (models.Length == 0 || !ProviderStatus(provider).Configured) continue;
                foreach (var model in models)
                {
                    var reference = new DesktopModelReference(provider.Name, model);
                    string alias = Text(root["modelAliases"] as JsonObject, reference.Prefixed) ?? model;
                    var show = (root["modelProviderNames"] as JsonObject)?[reference.Prefixed]?.GetValue<bool>() ?? !provider.BuiltIn;
                    choices.Add(new(reference, show ? $"{alias} ({provider.Name})" : alias));
                }
            }
            if (string.IsNullOrEmpty(modelId))
                modelId = Text(root, "activeProvider") + ":" + Text(root, "activeModel");
            var selected = choices.FirstOrDefault(c => c.Reference.Prefixed == modelId);
            // Early desktop conversations stored raw IDs. Never guess between two endpoints.
            if (selected is null && choices.Where(c => c.Reference.Model == modelId).Take(2).ToArray() is [var unique])
                selected = unique;
            if (selected is null) return new(choices, null, null);
            var configuration = Resolve(root, selected.Reference, qualified: true);
            if (configuration is null) return new(choices, null, null);
            qualifiedModels[configuration.Model] = configuration.ApiModel;
            catalogOwners[configuration.Model] = selected.Reference.Provider;
            automationProviders[configuration.Model] = configuration;
            return new(choices, selected, configuration);
        }
    }

    public Task SelectConversationModelAsync(StoredConversation conversation, DesktopModelReference model) =>
        Host.OpenConversation(conversation.Id).InvokeAsync(() =>
        {
            lock (automationGate)
            {
                if (Resolve(ProviderRoot(), model, qualified: true) is null)
                    throw new InvalidOperationException("This model is no longer available.");
                Store.SetConversationModel(conversation.Id, conversation.ModelId, model.Prefixed,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return true;
            }
        });
}
