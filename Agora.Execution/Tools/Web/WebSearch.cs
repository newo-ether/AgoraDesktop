using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Agora.Execution;

internal static class WebSearch
{
    internal static AgentToolResult Failure(JsonObject envelope, string code, Exception? failure = null)
    {
        envelope["error"] = code;
        if (failure is SearchFailure reason)
        {
            envelope["reason"] = reason.Code;
            envelope["message"] = reason.Message;
        }
        else if ((failure as InvalidDataException ?? failure?.InnerException as InvalidDataException) is { } data)
            envelope["message"] = data.Message == WebTransport.PublicAddressRequired
                ? WebTransport.PublicAddressRequired : "The web response could not be decoded.";
        else if (failure is not null)
            envelope["message"] = failure is HttpRequestException { StatusCode: { } status }
                ? $"HTTP {(int)status}" : failure.GetType().Name;
        return new(envelope.ToJsonString(), true);
    }

    internal static async Task<AgentToolResult> SearchAsync(HttpClient client, string provider, string key, string baseUrl,
        string query, int limit, JsonObject envelope, CancellationToken token)
    {
        JsonArray results;
        if (provider == "duckduckgo")
        {
            var duck = await DuckAsync(client, query, limit, token).ConfigureAwait(false);
            if (duck is null) return Failure(envelope, "captcha");
            results = duck;
        }
        else if (provider == "exa")
        {
            results = await WebTransport.ReadAsync(client,
                () => Request(provider, key, baseUrl, query, limit), token,
                body => ExaResponse.Parse(body, limit, key.Length == 0)).ConfigureAwait(false);
        }
        else
        {
            var body = await WebTransport.ReadAsync(client,
                () => Request(provider, key, baseUrl, query, limit), token).ConfigureAwait(false);
            var json = provider == "searxng" ? SearxngResponse(body) : JsonNode.Parse(body)!.AsObject();
            if (provider == "deepseek" && json.ContainsKey("error")) return Failure(envelope, "search_error");
            results = Normalize(provider, json, limit);
            if (provider == "tavily" && !string.IsNullOrWhiteSpace(json["answer"]?.ToString()))
                envelope["answer"] = json["answer"]!.ToString();
        }
        if (results.Count == 0) return Failure(envelope, "no_results");
        envelope["results"] = results;
        return new(envelope.ToJsonString());
    }

    private static HttpRequestMessage Request(string provider, string key, string baseUrl, string query, int limit)
    {
        static HttpRequestMessage Request(string endpoint, object? payload = null, string? header = null,
            string? value = null, string accept = "application/json")
        {
            var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, endpoint);
            request.Headers.Add("Accept", accept);
            if (header != null) request.Headers.Add(header, value);
            if (payload != null)
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            return request;
        }
        string q = WebUtility.UrlEncode(query);
        return provider switch
        {
            "brave" => Request($"https://api.search.brave.com/res/v1/web/search?q={q}&count={limit}",
                header: "X-Subscription-Token", value: key),
            "kagi" => Request("https://kagi.com/api/v1/search", new { query, workflow = "search", limit }, "Authorization", "Bearer " + key),
            "deepseek" => Request("https://api.deepseek.com/v1/tools/search",
                new { query, count = Math.Clamp(limit, 1, 10) }, "Authorization", "Bearer " + key),
            "serper" => Request("https://google.serper.dev/search", new { q = query, num = limit }, "X-API-KEY", key),
            "tavily" => Request("https://api.tavily.com/search", new
            {
                api_key = key, query, max_results = limit, search_depth = "advanced", include_answer = true
            }),
            "exa" when key.Length != 0 => Request("https://api.exa.ai/search",
                new { query, type = "auto", numResults = limit, contents = new { highlights = true } }, "x-api-key", key),
            "exa" => Request("https://mcp.exa.ai/mcp", new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "web_search_exa", arguments = new { query, objective = query, numResults = limit } }
            }, accept: "application/json, text/event-stream"),
            "searxng" => Request(SearxngUrl(baseUrl, q)),
            _ => throw new ArgumentException("Unknown search provider.")
        };
    }

    private static string SearxngUrl(string baseUrl, string query)
    {
        Uri uri;
        try { uri = WebTransport.Validate(baseUrl, false); }
        catch (ArgumentException) { throw MissingAddress(); }
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0) throw MissingAddress();
        string url = uri.AbsoluteUri.TrimEnd('/');
        if (!url.EndsWith("/search", StringComparison.Ordinal)) url += "/search";
        return url + "?q=" + query + "&format=json";

        static SearchFailure MissingAddress() => new("searxng_url_required",
            "Set a valid SearXNG base URL in Web Search settings.");
    }

    private static JsonObject SearxngResponse(string body)
    {
        try
        {
            // Reject duplicate keys in nested result rows before lazy access in Normalize.
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            if (JsonNode.Parse(body, documentOptions: options) is JsonObject json && json["results"] is JsonArray) return json;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { }
        throw new SearchFailure("searxng_invalid_response",
            "SearXNG returned an invalid response. Check the base URL and enable JSON output.");
    }

    private static JsonObject Item(string title, string url, string description) =>
        new() { ["title"] = title, ["url"] = url, ["description"] = description };

    internal static JsonArray Normalize(string provider, JsonObject json, int limit)
    {
        var rows = provider switch
        {
            "kagi" => json["data"]?["search"],
            "brave" => json["web"]?["results"],
            "serper" => json["organic"],
            _ => json["results"]
        };
        if (rows is not JsonArray array)
        {
            if (json["error"] is not null) throw new InvalidDataException("Search request failed.");
            return [];
        }
        var result = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var row in array.OfType<JsonObject>())
        {
            string Value(string key) => row[key]?.ToString().Trim() ?? "";
            var url = Value(provider == "serper" ? "link" : "url");
            if (url.Length == 0 || provider == "exa" && !seen.Add(url)) continue;
            string description = provider == "exa"
                ? string.Join("\n\n", (row["highlights"] as JsonArray ?? []).Select(s => s?.ToString().Trim()).Where(s => !string.IsNullOrEmpty(s)))
                : Value("snippet");
            if (description.Length == 0) description = provider == "exa"
                ? (Value("text").Length > 0 ? Value("text") : Value("summary"))
                : (Value("content").Length > 0 ? Value("content") : Value("description"));
            var item = Item(Value("title"), url, description);
            if (provider == "deepseek")
            {
                string snippet = Value("snippet");
                if (snippet.Length > 0) item["snippet"] = snippet;
                item["description"] = Value("summary") is { Length: > 0 } summary ? summary :
                    snippet.Length > 0 ? snippet : Value("content");
            }
            if (provider == "tavily")
            {
                item.Remove("description");
                item["content"] = Value("content");
                if (row["score"] != null) item["score"] = row["score"]!.DeepClone();
            }
            result.Add(item);
            if (result.Count == limit) break;
        }
        return result;
    }

    internal static JsonArray ExaText(JsonArray content, int limit)
    {
        var hits = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var text in content.OfType<JsonObject>().Select(item => item["text"]?.ToString() ?? ""))
        {
            foreach (var block in text.ReplaceLineEndings("\n").Split("\n\n---\n\n"))
            {
                string title = "", url = "";
                var description = new StringBuilder();
                bool inBody = false;
                foreach (var line in block.Split('\n'))
                {
                    if (inBody) description.AppendLine(line);
                    else if (line.StartsWith("Title: ")) title = line[7..].Trim();
                    else if (line.StartsWith("URL: ")) url = line[5..].Trim();
                    else if (line == "Highlights:") inBody = true;
                    else if (line.StartsWith("Text: ")) { description.AppendLine(line[6..]); inBody = true; }
                }
                if (url.Length == 0 || !seen.Add(url)) continue;
                hits.Add(Item(title, url, description.ToString().Trim()));
                if (hits.Count == limit) return hits;
            }
        }
        return hits;
    }

    private static async Task<JsonArray?> DuckAsync(HttpClient client, string query, int limit, CancellationToken token)
    {
        var data = new Dictionary<string, string> { ["q"] = query };
        var seen = new HashSet<string>();
        var items = new JsonArray();
        for (int page = 0; page < 5; page++)
        {
            string html = await WebTransport.ReadAsync(client, () => new HttpRequestMessage(HttpMethod.Post,
                "https://lite.duckduckgo.com/lite/") { Content = new FormUrlEncodedContent(data) }, token).ConfigureAwait(false);
            if (html.Contains("anomaly-modal") || html.Contains("challenge-form"))
                return items.Count == 0 ? null : items;
            using var doc = new HtmlParser().ParseDocument(html);
            var links = doc.QuerySelectorAll("a.result-link");
            var snippets = doc.QuerySelectorAll("td.result-snippet");
            for (int i = 0; i < links.Length; i++)
            {
                var href = links[i].GetAttribute("href") ?? "";
                if (href.StartsWith("//")) href = "https:" + href;
                if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) continue;
                var redirect = uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("uddg=", StringComparison.Ordinal));
                var url = redirect is null ? href : WebUtility.UrlDecode(redirect[5..]);
                if (string.IsNullOrEmpty(url) || !seen.Add(url)) continue;
                items.Add(Item(links[i].TextContent.Trim(), url, i < snippets.Length ? snippets[i].TextContent.Trim() : ""));
                if (items.Count == limit) return items;
            }
            if (doc.QuerySelector("input[name=vqd]")?.GetAttribute("value") is not { Length: > 0 } vqd ||
                doc.QuerySelector("input[name=s]")?.GetAttribute("value") is not { } next || !int.TryParse(next, out _)) break;
            data["s"] = next;
            data["vqd"] = vqd;
        }
        return items;
    }

    internal static string ReadableText(string html)
    {
        using var doc = new HtmlParser().ParseDocument(html);
        var output = new StringBuilder();
        var stack = new Stack<(INode Node, bool End)>();
        if (doc.Body != null) stack.Push((doc.Body, false));
        while (stack.TryPop(out var frame))
        {
            if (frame.End) { output.Append('\n'); continue; }
            if (frame.Node is IText text) { output.Append(text.Data); continue; }
            if (frame.Node is not IElement node ||
                node.LocalName is "script" or "style" or "noscript" or "svg" or "head" or "nav" or "header" or "footer" or "aside") continue;
            if (node.LocalName is "p" or "div" or "br" or "li" or "article" or "section" or "pre" or "tr" or "blockquote"
                or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                output.Append('\n');
                if (node.LocalName != "br") stack.Push((node, true));
            }
            for (var child = node.LastChild; child != null; child = child.PreviousSibling) stack.Push((child, false));
        }
        var collapsed = Regex.Replace(output.ToString(), @"[ \t\v\f\r]+", " ", RegexOptions.NonBacktracking);
        return Regex.Replace(Regex.Replace(collapsed, @" *\n *", "\n", RegexOptions.NonBacktracking),
            @"\n{3,}", "\n\n", RegexOptions.NonBacktracking).Trim();
    }
}
