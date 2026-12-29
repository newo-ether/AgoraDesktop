using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

// Never serialize the authenticated session, or its grant to run commands.
// Only the exact connection may reopen this account-protected record.
internal sealed class ShellCredentials
{
    public required string Binding { get; init; }
    public string? ApiKey { get; init; }
    public string? Password { get; init; }
    public string? PrivateKey { get; init; }
    public string? Passphrase { get; init; }

    internal static string For(ConchServerConfiguration server) =>
        JsonSerializer.Serialize(new[] { "conch", server.Id, server.Endpoint.AbsoluteUri });

    internal static string For(SshServerConfiguration server) =>
        JsonSerializer.Serialize(new { type = "ssh", server.Id, server.Host, server.Port, server.Username, server.HostKey });
}

// Publish a fresh immutable record before atomically switching the device reference.
// A failed settings write keeps the old definition and its original credential together.
internal sealed class ShellCredentialStore(DesktopSettingsStore settings, string root, IRecordProtection protection)
{
    private const string Purpose = "shell/credentials/v1";
    private const string Reference = "credentialRef";
    private readonly string directory = Path.Combine(root, "shell-credentials");
    private string FilePath(Guid reference) => Path.Combine(directory, reference.ToString("N") + ".dat");

    internal ShellCredentials? Read(JsonElement row, string binding)
    {
        if (!row.TryGetProperty(Reference, out var field) || field.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(field.GetString(), "N", out var reference)) return null;
        try
        {
            var file = new FileInfo(FilePath(reference));
            if (!file.Exists || file.Length is <= 0 or > 4194304) return null;
            byte[] plain = protection.Unprotect(Purpose, File.ReadAllBytes(file.FullName));
            try
            {
                var credential = JsonSerializer.Deserialize<ShellCredentials>(plain);
                return credential?.Binding == binding ? credential : null;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
        {
            // Missing or locked records make only this host unavailable. Never offer it to tools.
            return null;
        }
    }

    private Guid Write(ShellCredentials credentials)
    {
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid();
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        try
        {
            var stored = protection.Protect(Purpose, plain, true);
            if (stored.Length > 4194304) throw new InvalidDataException("Shell credential is too large.");
            using var file = new FileStream(FilePath(id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(stored);
            file.Flush(true);
            return id;
        }
        catch { Delete(id); throw; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Delete(Guid reference)
    {
        try { File.Delete(FilePath(reference)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static Guid? Ref(JsonObject? row) =>
        row?[Reference] is JsonValue value && value.TryGetValue<string>(out var text) &&
        Guid.TryParseExact(text, "N", out var id) ? id : null;

    internal void Retire(JsonObject row)
    {
        if (Ref(row) is { } id) Delete(id);
    }

    internal void Change(string section, string id, JsonObject? next = null, ShellCredentials? secret = null,
        bool retain = false, string? replace = null)
    {
        Guid? staged = secret == null ? null : Write(secret);
        Guid? retired = null;
        try
        {
            settings.Update(document =>
            {
                var previous = replace ?? section;
                var list = document[previous] as JsonArray;
                var row = list?.OfType<JsonObject>().SingleOrDefault(item => item["id"]?.GetValue<string>() == id);
                var previousRef = Ref(row);
                if (row != null) list!.Remove(row);
                var keep = retain && replace == null && staged == null && next != null;
                if (!keep) retired = previousRef;
                if (next == null) return;
                if ((keep ? previousRef : staged) is { } reference)
                    next[Reference] = reference.ToString("N");
                if (document[section] is not JsonArray entries) document[section] = entries = [];
                entries.Add(next);
            });
        }
        catch
        {
            if (secret != null && staged.HasValue) Delete(staged.Value);
            throw;
        }
        if (retired.HasValue) Delete(retired.Value);
    }
}
