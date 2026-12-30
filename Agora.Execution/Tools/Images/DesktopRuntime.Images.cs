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

    private (ImageEndpoint? Endpoint, string? Key) ReadImageModel(ImageEndpoint? expected = null)
    {
        // A retry may pick up an unrelated preference but must not change
        // the image target behind an already offered tool.
        return providerKeys.ReadPublished(Settings, root =>
        {
            var candidate = ImageModel(root, out var key);
            expected ??= candidate;
            return candidate == expected ? (candidate, key) : default;
        });
    }

    private ImageEndpoint? ImageModel(JsonObject settings, out string? key)
    {
        key = null;
        if (settings["imageGenEnabled"]?.GetValue<bool>() != true ||
            !DesktopModelReference.TryParse(Text(settings, "imageGenModel") ?? "", out var reference)) return null;
        var provider = Providers(settings).FirstOrDefault(p => p.Name == reference.Provider);
        if (provider is null || !SupportsImageGeneration(provider) ||
            !ProviderCatalogSnapshot.ModelIds(settings, provider).Contains(reference.Model)) return null;
        long connection;
        lock (automationGate) connection = providerRevisions.GetValueOrDefault(provider.Name).Connection;
        if (provider.IsAccountProvider)
        {
            if (!ProviderStatus(provider).Configured) return null;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(provider.BaseUrl)) return null;
            try { key = ActiveKey(settings, provider.Name); }
            catch (Exception error) when (ProviderCatalogSnapshot.Unavailable(error)) { return null; }
            if (!provider.IsUrlConfigured && string.IsNullOrEmpty(key)) return null;
        }
        var size = Text(settings, "imageGenSize");
        return new(provider.Name, provider.BaseUrl, reference.Model, provider.Protocol == ProviderProtocol.Gemini,
            string.IsNullOrWhiteSpace(size) ? "1024x1024" : size)
        {
            Account = provider.IsAccountProvider,
            Connection = connection
        };
    }

    private IEnumerable<AgentTool> ImageGenerationTools(string id)
    {
        var (captured, key) = ReadImageModel();
        if (captured is null) yield break;
        yield return new AgentTool("image_generate",
            "Generate or edit images. Results are displayed automatically. Pass up to 10 reference images as server/path pairs. " +
            (captured.Google ? "Native Gemini image API. Use aspect_ratio or image_size." :
                "OpenAI compatible images API. Use size, n (1–4), quality and optional edit mask."),
            ImageGenerationApi.Schema(captured.Google), async (args, token) =>
            {
                bool LocalAccess() => ShellEnabled && LocalShellEnabled && ChatSwitch(id, "shellEnabled");
                void RequireCurrent()
                {
                    token.ThrowIfCancellationRequested();
                    var live = ReadImageModel(captured);
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref exiting) != 0 || live.Endpoint != captured ||
                        live.Key != key || DisabledGroups(ChatSettings(id)).Contains("image"))
                        throw new InvalidDataException("Image settings changed. Request the tool again.");
                }
                try
                {
                    RequireCurrent();
                    return await ImageGenerationApi.GenerateAsync(http, captured, key, args, ModelImagePolicy.From(Settings.Read().Element),
                        (server, path, cancellation) => ReadImageSourceAsync(id, server, path, cancellation),
                        LocalAccess, token, RequireCurrent).ConfigureAwait(false);
                }
                catch (InvalidDataException error) { return new(error.Message, true); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("Image generation timed out.", true); }
            });
    }
}
