using System.Text.Json.Nodes;
using Agora.Providers;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public const string DefaultTranscriptionPrompt = "Please describe this image in detail. Include all visible text, data, charts, layout, and visual elements. Preserve the original language of any text shown.";

    private OpenAiChatConfiguration ConfigureImages(OpenAiChatConfiguration config)
    {
        config.ImagePolicy = () => ModelImagePolicy.From(Settings.Read().Element);
        JsonObject root;
        DesktopModelReference id;
        long connection;
        string? model;
        lock (automationGate)
        {
            root = ProviderRoot();
            if (root["imageTranscriptionEnabled"]?.GetValue<bool>() != true ||
                root["imageTranscriptionEnabledModels"] is not JsonArray models ||
                !models.Any(m => m?.GetValue<string>() == config.Model)) return config;
            model = Text(root, "imageTranscriptionModel");
            DesktopModelReference.TryParse(model ?? "", out id);
            connection = providerRevisions.GetValueOrDefault(id.Provider).Connection;
        }
        var source = Providers(root).FirstOrDefault(p => p.Name == id.Provider);
        OpenAiChatConfiguration? Resolve() => providerKeys.ReadPublished(Settings, current =>
        {
            lock (automationGate)
                if (Volatile.Read(ref exiting) != 0 || providerRevisions.GetValueOrDefault(id.Provider).Connection != connection)
                    return null;
            if (source == null || !ConnectionEdit.Matches(current, source) ||
                current["imageTranscriptionEnabled"]?.GetValue<bool>() != true ||
                current["imageTranscriptionEnabledModels"] is not JsonArray enabled ||
                !enabled.Any(m => m?.GetValue<string>() == config.Model) ||
                model != Text(current, "imageTranscriptionModel")) return null;
            return Catalog(current).Resolve(id, qualified: true);
        });
        var selected = Resolve();
        var prompt = Text(root, "imageTranscriptionPrompt");
        if (string.IsNullOrWhiteSpace(prompt)) prompt = DefaultTranscriptionPrompt;
        int batchSize = Math.Clamp(root["imageTranscriptionBatchSize"]?.GetValue<int>() ?? 3, 1, 10);
        config.Transcription = context => new ImageTranscription(context, () =>
        {
            if (selected != null && Resolve() is { } live && Volatile.Read(ref exiting) == 0 &&
                selected.AccountTransport?.Current?.Invoke() != false &&
                selected.Endpoint == live.Endpoint && selected.Protocol == live.Protocol &&
                selected.BearerToken == live.BearerToken &&
                (selected.AccountTransport is null) == (live.AccountTransport is null)) return selected;
            return null;
        }, MeteredClient(), prompt, batchSize);
        return config;
    }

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
