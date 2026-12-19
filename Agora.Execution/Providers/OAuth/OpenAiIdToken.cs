using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Agora.Execution;

/// <summary>OpenAI's OIDC discovery data, cached per instance.</summary>
internal sealed class OpenAiOidc(string issuer = OpenAiOidc.DefaultIssuer)
{
    public const string DefaultIssuer = "https://auth.openai.com";
    public string Issuer { get; } = issuer.TrimEnd('/');
    private string DiscoveryUrl => Issuer + "/.well-known/openid-configuration";
    private readonly SemaphoreSlim gate = new(1, 1);
    private JsonObject? discovery;
    private JsonArray? jwks;

    public async Task<JsonObject> GetDiscoveryAsync(HttpClient http, CancellationToken cancellationToken)
    {
        if (discovery is { } cached) return cached;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (discovery is { } existing) return existing;
            discovery = await GetJsonAsync(http, DiscoveryUrl, cancellationToken).ConfigureAwait(false);
            return discovery;
        }
        finally { gate.Release(); }
    }

    public async Task<string?> GetRevocationEndpointAsync(HttpClient http, CancellationToken cancellationToken)
    {
        var doc = await GetDiscoveryAsync(http, cancellationToken).ConfigureAwait(false);
        return OAuthHelpers.JsonString(doc, "revocation_endpoint");
    }

    public async Task<JsonArray> GetKeysAsync(bool refresh, HttpClient http, CancellationToken cancellationToken)
    {
        if (!refresh && jwks is { } cached) return cached;
        var doc = await GetDiscoveryAsync(http, cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!refresh && jwks is { } existing) return existing;
            var jwksUri = OAuthHelpers.JsonString(doc, "jwks_uri")
                ?? throw new OAuthException("OpenAI discovery has no jwks_uri");
            var response = await GetJsonAsync(http, jwksUri, cancellationToken).ConfigureAwait(false);
            if (response["keys"] is not JsonArray keys)
                throw new OAuthException("OpenAI JWKS has no keys");
            jwks = keys;
            return keys;
        }
        finally { gate.Release(); }
    }

    private static async Task<JsonObject> GetJsonAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (code, body) = await OAuthHelpers.ExecuteForTextAsync(http, request, cancellationToken).ConfigureAwait(false);
        if (code is < 200 or > 299) throw new OAuthException($"HTTP {code} from {url}");
        return OAuthHelpers.ParseObject(body) ?? throw new OAuthException($"Unreadable response from {url}");
    }
}

/// <summary>Verified identity from a SIWC ID token.</summary>
internal sealed record OpenAiIdentity(string Subject, string? Email, string? Plan = null);

/// <summary>
/// Checks an ID token the way the SIWC guide requires: RS256 signature against OpenAI's JWKS, then
/// issuer, audience (the issued client id), expiry and the nonce of this attempt.
/// </summary>
internal static class OpenAiIdToken
{
    private const long ClockSkewMs = 5 * 60 * 1000L;
    private const string AuthClaim = "https://api.openai.com/auth";

    public static async Task<OpenAiIdentity> VerifyAsync(
        string idToken,
        string clientId,
        string nonce,
        long nowMillis,
        OpenAiOidc oidc,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        string[] parts = idToken.Split('.');
        if (parts.Length != 3) throw new OAuthException("Malformed ID token");
        var header = DecodePart(parts[0]);
        var payload = DecodePart(parts[1]);
        if (!string.Equals(OAuthHelpers.JsonString(header, "alg"), "RS256", StringComparison.Ordinal))
            throw new OAuthException("Unexpected ID token algorithm");
        string? kid = OAuthHelpers.JsonString(header, "kid");
        byte[] signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        byte[] signature;
        try { signature = Pkce.Base64UrlDecode(parts[2]); }
        catch (Exception) { throw new OAuthException("Malformed ID token"); }

        bool valid = VerifyWith(await oidc.GetKeysAsync(refresh: false, http, cancellationToken).ConfigureAwait(false), kid, signed, signature)
            || VerifyWith(await oidc.GetKeysAsync(refresh: true, http, cancellationToken).ConfigureAwait(false), kid, signed, signature);
        if (!valid) throw new OAuthException("ID token signature is invalid");

        if (!string.Equals(OAuthHelpers.JsonString(payload, "iss"), oidc.Issuer, StringComparison.Ordinal))
            throw new OAuthException("ID token issuer mismatch");

        var audiences = ReadAudience(payload["aud"]);
        if (!audiences.Contains(clientId, StringComparer.Ordinal))
            throw new OAuthException("ID token audience mismatch");

        long exp = OAuthHelpers.JsonLong(payload, "exp") ?? throw new OAuthException("ID token has no expiry");
        if (exp * 1000L + ClockSkewMs < nowMillis)
            throw new OAuthException("ID token has expired");

        if (!string.Equals(OAuthHelpers.JsonString(payload, "nonce"), nonce, StringComparison.Ordinal))
            throw new OAuthException("ID token nonce mismatch");

        string? subject = OAuthHelpers.JsonString(payload, "sub");
        if (string.IsNullOrWhiteSpace(subject)) throw new OAuthException("ID token has no subject");

        string? plan = OAuthHelpers.JsonString(payload[AuthClaim] as JsonObject, "chatgpt_plan_type");
        return new OpenAiIdentity(subject, OAuthHelpers.JsonString(payload, "email"), plan);
    }

    /// <summary>Display only. Never use these optional claims to establish identity or grant access.</summary>
    public static string? DisplayPlan(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        string[] parts = token.Split('.');
        if (parts.Length != 3) return null;
        JsonObject? payload;
        try { payload = DecodePart(parts[1]); }
        catch (Exception) { return null; }
        string? plan = OAuthHelpers.JsonString(payload[AuthClaim] as JsonObject, "chatgpt_plan_type")
            ?? OAuthHelpers.JsonString(payload, "chatgpt_plan_type");
        return string.IsNullOrWhiteSpace(plan) ? null : plan;
    }

    private static List<string> ReadAudience(JsonNode? node)
    {
        var result = new List<string>();
        if (node is JsonValue value && value.TryGetValue<string>(out var single))
            result.Add(single);
        else if (node is JsonArray array)
            foreach (var item in array.OfType<JsonValue>())
                if (item.TryGetValue<string>(out var entry)) result.Add(entry);
        return result;
    }

    private static bool VerifyWith(JsonArray keys, string? kid, byte[] signed, byte[] signature)
    {
        foreach (var key in keys.OfType<JsonObject>())
        {
            if (!string.Equals(OAuthHelpers.JsonString(key, "kty"), "RSA", StringComparison.Ordinal)) continue;
            if (kid is not null && !string.Equals(OAuthHelpers.JsonString(key, "kid"), kid, StringComparison.Ordinal)) continue;
            try
            {
                string? n = OAuthHelpers.JsonString(key, "n");
                string? e = OAuthHelpers.JsonString(key, "e");
                if (string.IsNullOrEmpty(n) || string.IsNullOrEmpty(e)) continue;
                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Pkce.Base64UrlDecode(n),
                    Exponent = Pkce.Base64UrlDecode(e)
                });
                if (rsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    private static JsonObject DecodePart(string part)
    {
        try
        {
            string json = Encoding.UTF8.GetString(Pkce.Base64UrlDecode(part));
            return OAuthHelpers.ParseObject(json) ?? throw new OAuthException("Malformed ID token");
        }
        catch (OAuthException) { throw; }
        catch (Exception) { throw new OAuthException("Malformed ID token"); }
    }
}
