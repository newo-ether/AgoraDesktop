using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Dispose operation-specific restricted clients, never the caller's shared transport.
internal sealed class WebSearchTools(Func<WebSearchConfiguration> current, Func<string, bool> enabled,
    Func<int> limitNow, HttpClient http, Func<bool, HttpClient>? restrictedClient)
{
    internal IEnumerable<AgentTool> Definitions(string id)
    {
        int max = limitNow();
        bool Enabled() => enabled(id);
        yield return new AgentTool("web_search", "Search the web for current information. Use this to find facts, news, or data not in your training set.",
            new JsonObjectPayload($$$"""{"type":"object","properties":{"query":{"type":"string","description":"The search query to execute."},"num_results":{"type":"integer","minimum":1,"maximum":{{{max}}},"default":{{{max}}}}},"required":["query"]}"""),
            async (args, token) =>
            {
                if (!Enabled()) return new("Web Search is disabled.", true);
                var configuration = current();
                string provider = configuration.WebSearchProvider;
                string label = provider == "brave" ? "Brave Search" : WebSearchConfiguration.WebProviderName(provider);
                var query = args.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
                var envelope = new JsonObject { ["type"] = "web_search", ["provider"] = label, ["query"] = query };
                if (string.IsNullOrWhiteSpace(query)) return WebSearch.Failure(envelope, "no_query");
                int count = Math.Min(max, limitNow());
                if (args.TryGetProperty("num_results", out var value) && int.TryParse(value.ToString(), out int n)) count = Math.Clamp(n, 1, count);
                var key = configuration.ReadWebKey(provider);
                if (provider is not ("duckduckgo" or "searxng" or "exa") && string.IsNullOrWhiteSpace(key))
                    return WebSearch.Failure(envelope, "no_api_key");
                try
                {
                    using var client = restrictedClient?.Invoke(provider != "searxng");
                    return await WebSearch.SearchAsync(client ?? http, provider, key, configuration.WebSearchBaseUrl, query, count, envelope, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return WebSearch.Failure(envelope, "search_error", error); }
            });
        yield return new AgentTool("web_fetch", "Fetch and read the full text of a web page. Use after web_search when more detail is needed.",
            new JsonObjectPayload("""{"type":"object","properties":{"url":{"type":"string","description":"HTTP(S) URL of the page to fetch."},"maxChars":{"type":"integer","minimum":1,"maximum":100000,"default":8000,"description":"If truncated is true, call again with a larger maxChars."}},"required":["url"]}"""),
            async (args, token) =>
            {
                if (!Enabled()) return new("Web Search is disabled.", true);
                var url = args.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var envelope = new JsonObject { ["type"] = "web_fetch", ["url"] = url };
                if (string.IsNullOrWhiteSpace(url)) return WebSearch.Failure(envelope, "no_url");
                int limit = args.TryGetProperty("maxChars", out var v) && int.TryParse(v.ToString(), out int n) ? Math.Clamp(n, 1, 100000) : 8000;
                try
                {
                    using var client = restrictedClient?.Invoke(true);
                    var uri = WebTransport.Validate(url, true);
                    string html = await WebTransport.ReadAsync(client ?? http,
                        () => new HttpRequestMessage(HttpMethod.Get, uri), token, followRedirects: true).ConfigureAwait(false);
                    string text = WebSearch.ReadableText(html);
                    if (limit < text.Length && char.IsHighSurrogate(text[limit - 1])) limit--;
                    envelope["text"] = text[..Math.Min(limit, text.Length)];
                    envelope["truncated"] = text.Length > limit;
                    envelope["totalChars"] = text.Length;
                    return new(envelope.ToJsonString());
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { return WebSearch.Failure(envelope, "fetch_error", error); }
            });
    }

}
