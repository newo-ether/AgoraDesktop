using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

/// <summary>A sign-in failure whose message is safe to show the user.</summary>
public class OAuthException(string message) : IOException(message);

public enum AccountDetailKind
{
    Plan,
    Balance,
    BonusBalance
}

/// <summary>One labelled account fact; the settings page localizes <see cref="Kind"/>.</summary>
public sealed record AccountDetail(AccountDetailKind Kind, string Value);

/// <summary>Observable account state for the settings page.</summary>
public sealed record OAuthAccountState(
    bool SignedIn = false,
    string? Account = null,
    bool Busy = false,
    string? Error = null,
    IReadOnlyList<AccountDetail>? Details = null,
    bool PlanAccessGranted = false,
    string? DeviceCode = null)
{
    public IReadOnlyList<AccountDetail> Details { get; init; } = Details ?? [];
}

public interface IProviderAccountStatus
{
    string ProviderName { get; }
    OAuthAccountState State { get; }
    IReadOnlyList<AccountDetailKind> DetailKinds { get; }
    bool SignedIn { get; }
    Task RefreshDetailsAsync(CancellationToken cancellationToken = default);
}

/// <summary>Transport credentials and sign-in operations stay with the execution layer.</summary>
public interface IOAuthAccount : IProviderAccountStatus
{
    event Action<OAuthAccountState>? StateChanged;
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);
    Task<bool> OnUnauthorizedAsync(CancellationToken cancellationToken = default);
    Task SignInAsync(CancellationToken cancellationToken = default);
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

// Process-local identity. Keep this across token rotations and replace it on each sign-in,
// even if the provider returns identical credentials. A request never retains the credential.
internal sealed class AccountLogin { }

internal interface IAccountSession : IOAuthAccount
{
    AccountLogin? Login { get; }
    Task<IReadOnlyDictionary<string, string>> HeadersAsync(AccountLogin login, CancellationToken token);
    Task<bool> ReauthorizeAsync(AccountLogin login, CancellationToken token);
}

internal interface IOAuthCredentialStore
{
    string? Read();
    void Write(string plaintext);
    void Delete();
}

internal sealed class MemoryOAuthCredentialStore : IOAuthCredentialStore
{
    private readonly object gate = new();
    private string? value;

    public string? Read() { lock (gate) return value; }
    public void Write(string plaintext) { lock (gate) value = plaintext; }
    public void Delete() { lock (gate) value = null; }
}

/// <summary>
/// One encrypted credential record in local no-backup storage (<c>oauth/&lt;name&gt;.dat</c>).
/// Platform-protected for the local user, outside settings and backup archives.
/// </summary>
internal sealed class ProtectedOAuthCredentialStore(string rootDirectory, string name, IRecordProtection protection) : IOAuthCredentialStore
{
    private readonly string path = Path.Combine(rootDirectory, "oauth", name + ".dat");
    private readonly object gate = new();

    public string? Read()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(path)) return null;
                byte[] stored = File.ReadAllBytes(path);
                if (stored.Length == 0) return null;
                byte[] plain = protection.Unprotect("oauth/" + name, stored);
                try
                {
                    string text = Encoding.UTF8.GetString(plain);
                    return string.IsNullOrWhiteSpace(text) ? null : text;
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception) { return null; }
        }
    }

    public void Write(string plaintext)
    {
        lock (gate)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            byte[] plain = Encoding.UTF8.GetBytes(plaintext);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] stored = protection.Protect("oauth/" + name, plain, !File.Exists(path));
                File.WriteAllBytes(temp, stored);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                File.Delete(temp);
            }
        }
    }

    public void Delete()
    {
        lock (gate)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }
    }
}

internal static class Pkce
{
    public static string RandomToken(int bytes = 32)
    {
        byte[] buffer = RandomNumberGenerator.GetBytes(bytes);
        return Base64UrlEncode(buffer);
    }

    public static string Challenge(string verifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    public static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/');
        int remainder = padded.Length % 4;
        if (remainder == 2) padded += "==";
        else if (remainder == 3) padded += "=";
        else if (remainder != 0) throw new FormatException("Invalid base64url length.");
        return Convert.FromBase64String(padded);
    }
}

internal abstract record CallbackReply
{
    public sealed record Page(string Title, string Message) : CallbackReply;
    public sealed record Redirect(string Url) : CallbackReply;
}

/// <summary>
/// Minimal HTTP listener on 127.0.0.1 for one OAuth redirect. Only <c>path</c> is answered;
/// probes such as /favicon.ico get 404 while the listener keeps waiting.
/// </summary>
internal sealed class LoopbackCallbackServer : IDisposable
{
    private readonly TcpListener listener;
    public int Port { get; }

    private LoopbackCallbackServer(TcpListener listener)
    {
        this.listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static LoopbackCallbackServer Open(int preferredPort)
    {
        try { return StartOn(preferredPort); }
        catch (SocketException) { return StartOn(0); }
    }

    private static LoopbackCallbackServer StartOn(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return new LoopbackCallbackServer(listener);
    }

    public async Task<T> AwaitAsync<T>(
        string path,
        Func<IReadOnlyDictionary<string, string>, Task<(T Value, CallbackReply Reply)>> respond,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            var handled = await HandleAsync(client, path, respond, cancellationToken).ConfigureAwait(false);
            if (handled.HasValue) return handled.Value.Value;
        }
    }

    private readonly struct Box<T>(T value)
    {
        public T Value { get; } = value;
    }

    private static async Task<Box<T>?> HandleAsync<T>(
        TcpClient client,
        string path,
        Func<IReadOnlyDictionary<string, string>, Task<(T Value, CallbackReply Reply)>> respond,
        CancellationToken cancellationToken)
    {
        client.ReceiveTimeout = 15_000;
        client.SendTimeout = 15_000;
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        string? requestLine;
        try { requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false); }
        catch (IOException) { return null; }
        if (string.IsNullOrWhiteSpace(requestLine)) return null;
        while (true)
        {
            string? header;
            try { header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false); }
            catch (IOException) { break; }
            if (string.IsNullOrEmpty(header)) break;
        }
        string[] parts = requestLine.Split(' ');
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.Ordinal) ||
            !Uri.TryCreate("http://127.0.0.1" + parts[1], UriKind.Absolute, out var uri) ||
            !string.Equals(uri.AbsolutePath, path, StringComparison.Ordinal))
        {
            await WriteAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Not found", null, cancellationToken).ConfigureAwait(false);
            return null;
        }
        var parameters = ParseQuery(uri.Query);
        var (value, reply) = await respond(parameters).ConfigureAwait(false);
        switch (reply)
        {
            case CallbackReply.Page page:
                await WriteAsync(stream, "200 OK", "text/html; charset=utf-8", RenderPage(page.Title, page.Message), null, cancellationToken).ConfigureAwait(false);
                break;
            case CallbackReply.Redirect redirect:
                await WriteAsync(stream, "302 Found", "text/plain; charset=utf-8", "Redirecting...", redirect.Url, cancellationToken).ConfigureAwait(false);
                break;
        }
        return new Box<T>(value);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;
        string trimmed = query[0] == '?' ? query[1..] : query;
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = pair.IndexOf('=');
            string rawKey = idx >= 0 ? pair[..idx] : pair;
            string rawValue = idx >= 0 ? pair[(idx + 1)..] : "";
            string key = WebUtility.UrlDecode(rawKey);
            string value = WebUtility.UrlDecode(rawValue);
            result[key] = value;
        }
        return result;
    }

    private static string RenderPage(string title, string message) =>
        "<!doctype html><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
        $"<title>{EscapeHtml(title)}</title><style>body{{font-family:system-ui,sans-serif;max-width:28rem;margin:18vh auto;padding:0 1.5rem;line-height:1.5}}</style>" +
        $"<h1>{EscapeHtml(title)}</h1><p>{EscapeHtml(message)}</p>";

    private static string EscapeHtml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static async Task WriteAsync(NetworkStream stream, string status, string contentType, string body,
        string? location, CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        var headers = new StringBuilder();
        headers.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        headers.Append("Content-Type: ").Append(contentType).Append("\r\n");
        headers.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        headers.Append("Cache-Control: no-store\r\n");
        if (location is not null) headers.Append("Location: ").Append(location).Append("\r\n");
        headers.Append("Connection: close\r\n\r\n");
        byte[] head = Encoding.ASCII.GetBytes(headers.ToString());
        try
        {
            await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) { }
    }

    public void Dispose()
    {
        try { listener.Stop(); }
        catch (Exception) { }
    }
}

internal static class OAuthHelpers
{
    public static void OpenSystemBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            throw new OAuthException("Could not open browser for sign-in: " + error.Message);
        }
    }

    public static async Task<(int StatusCode, string Body)> ExecuteForTextAsync(HttpClient http, HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new OAuthException("Network error during sign-in: " + error.Message);
        }
    }

    public static string? JsonString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static long? JsonLong(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var number)) return number;
        if (value.TryGetValue<int>(out var intNumber)) return intNumber;
        if (value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed)) return parsed;
        return null;
    }

    public static int? JsonInt(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<long>(out var longNumber) && longNumber is >= int.MinValue and <= int.MaxValue) return (int)longNumber;
        if (value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return parsed;
        return null;
    }

    public static JsonObject? ParseObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
