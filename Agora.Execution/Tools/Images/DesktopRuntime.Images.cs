using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private static bool SupportsImageGeneration(DesktopProviderInfo provider) =>
        provider.Protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses or ProviderProtocol.Gemini;

    public IReadOnlyList<DesktopModelReference> ImageGenerationModels()
    {
        var root = ProviderRoot();
        return Providers(root).Where(SupportsImageGeneration)
            .SelectMany(p => ProviderCatalogSnapshot.ModelIds(root, p).Order(StringComparer.OrdinalIgnoreCase).Select(m => new DesktopModelReference(p.Name, m)))
            .ToArray();
    }

    private ImageEndpoint? ImageModel(JsonObject settings)
    {
        if (settings["imageGenEnabled"]?.GetValue<bool>() != true ||
            !DesktopModelReference.TryParse(Text(settings, "imageGenModel") ?? "", out var reference)) return null;
        var provider = Providers(settings).FirstOrDefault(p => p.Name == reference.Provider);
        if (provider is null || !SupportsImageGeneration(provider) || !ProviderCatalogSnapshot.ModelIds(settings, provider).Contains(reference.Model) ||
            !ProviderStatus(provider).Configured) return null;
        var size = Text(settings, "imageGenSize");
        return new(provider.Name, provider.BaseUrl, reference.Model, provider.Protocol == ProviderProtocol.Gemini,
            string.IsNullOrWhiteSpace(size) ? "1024x1024" : size);
    }

    private IEnumerable<AgentTool> ImageGenerationTools(string id)
    {
        var captured = ImageModel(ProviderRoot());
        if (captured is null) yield break;
        yield return new AgentTool("image_generate",
            "Generate or edit images. Results are displayed automatically. Pass up to 10 reference images as server/path pairs. " +
            (captured.Google ? "Native Gemini image API. Use aspect_ratio or image_size." :
                "OpenAI compatible images API. Use size, n (1–4), quality and optional edit mask."),
            ImageGenerationApi.Schema(captured.Google), async (args, token) =>
            {
                bool LocalAccess() => ShellEnabled && LocalShellEnabled && ChatSwitch(id, "shellEnabled");
                try
                {
                    string? key;
                    lock (automationGate)
                    {
                        var current = ProviderRoot();
                        if (ImageModel(current) != captured || DisabledGroups(ChatSettings(id)).Contains("image"))
                            return new("Image settings changed. Request the tool again.", true);
                        key = ActiveKey(current, captured.Provider);
                    }
                    return await ImageGenerationApi.GenerateAsync(http, captured, key, args, ModelImagePolicy.From(Settings.Read().Element),
                        (server, path, cancellation) => ReadImageSourceAsync(id, server, path, cancellation),
                        LocalAccess, token).ConfigureAwait(false);
                }
                catch (InvalidDataException error) { return new(error.Message, true); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Image generation timed out.", true); }
            });
    }
}
