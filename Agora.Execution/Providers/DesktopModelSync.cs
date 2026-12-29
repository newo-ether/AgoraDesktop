using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Agora.Providers;

namespace Agora.Execution;

/// <summary>A model owned by a provider, referenced as "Provider:model" (the phone's ModelId wire format).</summary>
public sealed record DesktopModelReference(string Provider, string Model)
{
    public string Prefixed => Provider + ":" + Model;

    public static bool TryParse(string value, out DesktopModelReference reference)
    {
        int separator = value.IndexOf(':');
        if (separator <= 0 || separator == value.Length - 1) { reference = new("", value); return false; }
        reference = new DesktopModelReference(value[..separator], value[(separator + 1)..]);
        return true;
    }
}

public sealed record DesktopModelFetchResult(IReadOnlyList<string>? Models, string? Error)
{
    internal IReadOnlyDictionary<string, ModelCapacity>? Capacities { get; init; }
}

/// <summary>
/// Fetches a provider's model list for the Models page's sync action. The parsing mirrors the phone's
/// list endpoints per protocol; DesktopModelSyncTests covers every branch over a loopback server.
/// </summary>
public static class DesktopModelSync
{
    public static async Task<DesktopModelFetchResult> FetchAsync(DesktopProviderInfo provider, string? key,
        HttpClient? http = null, CancellationToken cancellationToken = default)
    {
        string baseUrl = (provider.BaseUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            return new(null, "Set a valid base URL for this Provider.");
        string apiKey = (key ?? "").Trim();
        string url = baseUrl + (provider.Protocol == ProviderProtocol.Ollama ? "/api/tags" : "/models");
        if (provider.Protocol == ProviderProtocol.Gemini && apiKey.Length > 0) url += "?key=" + Uri.EscapeDataString(apiKey);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var request) || request.Scheme is not ("http" or "https"))
            return new(null, "Set a valid base URL for this Provider.");
        using var message = new HttpRequestMessage(HttpMethod.Get, request);
        if (provider.Protocol == ProviderProtocol.Anthropic)
        {
            if (apiKey.Length == 0) return new(null, "Add an API key to fetch models.");
            message.Headers.Add("x-api-key", apiKey);
            message.Headers.Add("anthropic-version", "2023-06-01");
        }
        else if (provider.Protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses && apiKey.Length > 0)
            message.Headers.Authorization = new("Bearer", apiKey);
        using var ownedClient = http is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) }
            : null;
        http ??= ownedClient!;
        HttpResponseMessage response;
        try { response = await http.SendAsync(message, cancellationToken); }
        catch (Exception failure)
        {
            return new(null, failure is OperationCanceledException ? "The request was canceled." : "The request failed: " + failure.GetType().Name);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode) return new(null, "The Provider returned HTTP " + (int)response.StatusCode + ".");
            JsonNode? json;
            try { json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)); }
            catch (Exception) { return new(null, "The Provider returned an unreadable model list."); }
            JsonNode? list = json is JsonObject parsed
                ? (provider.Protocol is ProviderProtocol.Gemini or ProviderProtocol.Ollama ? parsed["models"] : parsed["data"])
                : null;
            if (list is not JsonArray array) return new(null, "The Provider did not return a model list.");
            static string Field(JsonObject item, string key) => item[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
            IReadOnlyList<string> models = provider.Protocol is ProviderProtocol.Gemini or ProviderProtocol.Ollama
                ? [.. array.OfType<JsonObject>().Select(item => Field(item, "name"))
                    .Select(name => name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name)
                    .Where(name => name.Length > 0)]
                : [.. array.OfType<JsonObject>().Select(item => Field(item, "id")).Where(id => id.Length > 0)];
            if (models.Count != array.Count || models.Any(string.IsNullOrWhiteSpace))
                return new(null, "The Provider returned an invalid model list.");
            var capacities = new Dictionary<string, ModelCapacity>(StringComparer.Ordinal);
            for (int i = 0; i < models.Count; i++)
                if (ModelCapacity.FromCatalog(array[i]!.AsObject()) is { } capacity)
                    capacities[models[i]] = capacity;
            return new(models, null) { Capacities = capacities.Count == 0 ? null : capacities };
        }
    }

    internal static async Task<DesktopModelFetchResult> FetchAccountAsync(
        DesktopProviderInfo provider,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>> resolveHeaders,
        Func<CancellationToken, Task<bool>>? reauthorize,
        HttpClient? http = null,
        CancellationToken cancellationToken = default)
    {
        bool isChatGpt = string.Equals(provider.Name, ChatGptAccount.ProviderDisplayName, StringComparison.Ordinal);
        bool isOpenCode = provider.Name == OpenCodeAccount.ProviderDisplayName;
        string fallbackBase = isChatGpt ? "https://api.openai.com/v1" : "https://api.deepseek.com";
        string baseUrl = isOpenCode ? OpenCodeAccount.GoBaseUrl
            : string.IsNullOrWhiteSpace(provider.BaseUrl) ? fallbackBase : provider.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            return new(null, "Set a valid base URL for this Provider.");
        string url = baseUrl + "/models";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var requestUri) || requestUri.Scheme is not ("http" or "https"))
            return new(null, "Set a valid base URL for this Provider.");

        using var ownedClient = http is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) }
            : null;
        http ??= ownedClient!;

        bool reauthorized = false;
        while (true)
        {
            IReadOnlyDictionary<string, string> headers;
            try { headers = await resolveHeaders(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return new(null, "The request was canceled."); }
            catch (Exception failure) { return new(null, string.IsNullOrWhiteSpace(failure.Message) ? failure.GetType().Name : failure.Message); }

            using var message = new HttpRequestMessage(HttpMethod.Get, requestUri);
            foreach (var (k, v) in headers) message.Headers.TryAddWithoutValidation(k, v);

            HttpResponseMessage response;
            try { response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false); }
            catch (Exception failure)
            {
                return new(null, failure is OperationCanceledException ? "The request was canceled." : "The request failed: " + failure.GetType().Name);
            }

            using (response)
            {
                if ((int)response.StatusCode == 401 && !reauthorized && reauthorize is not null)
                {
                    reauthorized = true;
                    if (await reauthorize(cancellationToken).ConfigureAwait(false))
                        continue;
                }
                if (!response.IsSuccessStatusCode)
                    return new(null, "The Provider returned HTTP " + (int)response.StatusCode + ".");

                JsonNode? json;
                try { json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)); }
                catch (Exception) { return new(null, "The Provider returned an unreadable model list."); }

                if (json is not JsonObject parsed)
                    return new(null, "The Provider did not return a model list.");

                if (isChatGpt)
                {
                    var models = ChatGptResponsesAdapter.ParseModels(parsed);
                    if (models.Count == 0) return new(null, "The Provider did not return a model list.");
                    return new(models, null);
                }

                if (parsed["data"] is not JsonArray array)
                    return new(null, "The Provider did not return a model list.");
                var entries = array.OfType<JsonObject>()
                    .Where(item => !isOpenCode || OAuthHelpers.JsonString(item, "type") == "chat");
                var ids = entries
                    .Select(item => item["id"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "")
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToList();
                if (ids.Count == 0) return new(null, "The Provider did not return a model list.");
                var capacities = new Dictionary<string, ModelCapacity>(StringComparer.Ordinal);
                foreach (var item in entries)
                {
                    if (item["id"] is JsonValue v && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
                        && ModelCapacity.FromCatalog(item) is { } capacity)
                        capacities[id] = capacity;
                }
                return new(ids, null) { Capacities = capacities.Count == 0 ? null : capacities };
            }
        }
    }
}

public sealed partial class DesktopRuntime
{
    /// <summary>Models the user enabled, in provider order; drives the default-model picker.</summary>
    public IReadOnlyList<DesktopModelReference> ReadEnabledModels()
    {
        var root = JsonNode.Parse(Settings.Read().Json)!.AsObject();
        if (root["enabledModels"] is not JsonArray array) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var references = new List<DesktopModelReference>();
        foreach (var item in array.OfType<JsonValue>())
        {
            var text = item.GetValue<string>();
            if (DesktopModelReference.TryParse(text, out var reference) && seen.Add(reference.Prefixed)) references.Add(reference);
        }
        return references;
    }

    public void SetEnabledModels(IReadOnlyList<DesktopModelReference> references)
    {
        lock (automationGate)
        {
            Settings.Update(root =>
            {
                var array = new JsonArray();
                foreach (var text in references.Select(r => r.Prefixed).Distinct(StringComparer.Ordinal)) array.Add(text);
                root["enabledModels"] = array;
                if (Text(root, "activeProvider") is { } name && Text(root, "activeModel") is { } model
                    && !Enabled(root, new(name, model))) ClearSelection(root);
            });
            RefreshProviderBindings();
        }
    }

    /// <summary>Per-provider model lists captured by "Sync from All Providers". Desktop-only: the
    /// portable archive never carries fetchedModels, so it stays out of phone round trips.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ReadFetchedModels()
    {
        var root = JsonNode.Parse(Settings.Read().Json)!.AsObject();
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (root["fetchedModels"] is not JsonObject map) return result;
        foreach (var item in map)
        {
            if (item.Value is not JsonArray array) continue;
            var models = array.OfType<JsonValue>().Select(field => field.GetValue<string>()).Where(model => !string.IsNullOrWhiteSpace(model)).ToList();
            if (models.Count > 0) result[item.Key] = models;
        }
        return result;
    }

    public void SetFetchedModels(string provider, IReadOnlyList<string> models) =>
        SetFetchedModels(provider, models, null);

    private void SetFetchedModels(string provider, IReadOnlyList<string> models,
        IReadOnlyDictionary<string, ModelCapacity>? capacities)
    {
        lock (automationGate)
        {
            Settings.Update(root =>
            {
                if (root["fetchedModels"] is not JsonObject map) root["fetchedModels"] = map = new JsonObject();
                if (models.Count == 0) map.Remove(provider);
                else
                {
                    var array = new JsonArray();
                    foreach (var model in models.Distinct(StringComparer.Ordinal)) array.Add(model);
                    map[provider] = array;
                }
                (root["fetchedModelLimits"] as JsonObject)?.Remove(provider);
                if (Providers(root).FirstOrDefault(p => p.Name == provider) is { } current)
                {
                    if (capacities != null)
                    {
                        if (root["fetchedModelLimits"] is not JsonObject limits)
                            root["fetchedModelLimits"] = limits = new JsonObject();
                        limits[provider] = new JsonObject
                        {
                            ["source"] = ModelCapacity.Source(current),
                            ["models"] = System.Text.Json.JsonSerializer.SerializeToNode(capacities)
                        };
                    }
                    PruneModels(root, current);
                }
            });
            ProviderEdited(provider, provider, connection: false);
        }
    }
}
