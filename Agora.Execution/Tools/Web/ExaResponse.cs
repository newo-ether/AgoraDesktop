using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Only locally constructed messages can enter the durable tool result. Provider
// error text can contain a request echo, authentication material or a proxy page.
internal sealed class SearchFailure(string code, string message, bool retryable = false) : Exception(message)
{
    internal string Code => code;
    internal bool Retryable => retryable;
}

internal static class ExaResponse
{
    internal static JsonArray Parse(string body, int limit, bool mcp)
    {
        try
        {
            var root = ReadEnvelope(body.Trim().TrimStart('\uFEFF').TrimStart(), mcp);
            if (root["error"] is { } error)
            {
                var rpc = error as JsonObject;
                int? code = rpc?["code"] is JsonValue id && id.TryGetValue<int>(out int value) ? value : null;
                throw Rejected((rpc?["message"] ?? error).ToString(), code, mcp ? "rpc" : "api");
            }
            if (root["results"] is JsonArray) return WebSearch.Normalize("exa", root, limit);
            if (!mcp || root["result"] is not JsonObject result) throw Invalid();
            if (result["isError"]?.GetValue<bool>() == true)
            {
                var text = (result["content"] as JsonArray)?.OfType<JsonObject>()
                    .Select(item => item["text"]?.ToString()).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                throw Rejected(text ?? "", null, "tool");
            }
            if (result["structuredContent"] is JsonObject structured && structured["results"] is JsonArray)
                return WebSearch.Normalize("exa", structured, limit);
            if (result["content"] is not JsonArray content) throw Invalid();
            var hits = WebSearch.ExaText(content, limit);
            if (hits.Count > 0) return hits;
            foreach (var item in content.OfType<JsonObject>())
            {
                var text = item["text"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(text)) continue;
                if (text.Contains("No search results found", StringComparison.OrdinalIgnoreCase)) return [];
                var failure = Rejected(text, null, "tool");
                if (failure.Code != "exa_tool") throw failure;
            }
            throw Invalid();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw Invalid();
        }
    }

    private static SearchFailure Invalid() =>
        new("exa_invalid_response", "Exa returned an unreadable search response.");

    private static JsonObject ReadEnvelope(string body, bool mcp)
    {
        if (!mcp || body.StartsWith('{'))
        {
            var json = JsonNode.Parse(body) as JsonObject ?? throw Invalid();
            if (mcp && json.ContainsKey("id") && !MatchesRequest(json) && !UnboundError(json)) throw Missing();
            return json;
        }

        // Exa may interleave comments, progress notifications and unrelated IDs.
        // Match the top-level ID of our web_search_exa call, including multiline SSE.
        bool malformed = false;
        JsonObject? rpcError = null;
        foreach (var block in body.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var data = string.Join("\n", block.Split('\n')
                .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line[5..].TrimStart()));
            if (string.IsNullOrWhiteSpace(data) || data == "[DONE]") continue;
            try
            {
                if (JsonNode.Parse(data) is not JsonObject json) continue;
                if (MatchesRequest(json)) return json;
                if (UnboundError(json)) rpcError ??= json;
            }
            catch (JsonException) { malformed = true; }
        }
        if (rpcError != null) return rpcError;
        throw malformed ? Invalid() : Missing();
    }

    private static bool MatchesRequest(JsonObject obj) =>
        obj["id"] is JsonValue id && id.TryGetValue<int>(out var value) && value == 1;

    // JSON-RPC permits a null id when a server could not identify the request.
    // Such an error never supersedes a reply matching our actual request.
    private static bool UnboundError(JsonObject obj) =>
        obj["id"] == null && obj["error"] != null && obj["method"] == null;

    private static SearchFailure Missing() =>
        new("exa_missing_response", "The Exa stream ended without a response to this search.");

    private static SearchFailure Rejected(string detail, int? code, string source)
    {
        bool Has(string value) => detail.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (code is 401 or 403 || Has("unauthorized") || Has("invalid api key") || Has("invalid_api_key"))
            return new("exa_auth", "Exa rejected authentication. Check the Web Search API key.");
        if (code == 402 || Has("quota") || Has("insufficient credits") || Has("out of credits") || Has("payment required"))
            return new("exa_quota", "Exa search quota exhausted. Check your available credits.");
        if (code == -32602 || Has("invalid params") || Has("invalid arguments"))
            return new("exa_parameters", "Exa rejected the search parameters.");
        if (code == 429 || Has("rate limit") || Has("rate_limit") || Has("too many requests"))
            return new("exa_rate_limit", "Exa rate limit reached. Try again later.");
        if (code is 408 or 504 || Has("timed out") || Has("timeout"))
            return new("exa_timeout", "Exa timed out while searching.", true);
        if (code is 500 or 502 or 503 || Has("temporarily unavailable") || Has("service unavailable") || Has("bad gateway"))
            return new("exa_unavailable", "Exa is temporarily unavailable.", true);
        return source switch
        {
            "rpc" => new("exa_rpc", code is null ? "Exa rejected the RPC request." : $"Exa returned RPC error {code}."),
            "api" => new("exa_api", "The Exa Search API rejected this request."),
            _ => new("exa_tool", "Exa reported that its search tool failed.")
        };
    }
}
