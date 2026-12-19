using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Agora.Execution;

public sealed record SubmissionMessage(string Id, string Title, string Body, string? ButtonText = null);
public sealed record SubmissionResponse(bool Accepted, SubmissionMessage? Message = null);

// Android util/SubmissionFeedback.kt: a crash report or rating is accepted when the endpoint
// answers 2xx. The same answer may carry one follow-up message dialog; malformed content never
// downgrades an accepted submission.
internal static class SubmissionFeedback
{
    public const string CrashEndpoint = "https://newoether.com/crash";
    public const string RatingEndpoint = "https://newoether.com/api/rating";
    private const int MaxResponseBytes = 65_536;

    internal static SubmissionMessage? ParseMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return null;
            string? Text(string key, int limit)
            {
                if (!message.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String) return null;
                string value = field.GetString()!.Trim();
                return value.Length is > 0 && value.Length <= limit ? value : null;
            }
            string? id = Text("id", 128), title = Text("title", 200), text = Text("body", 8000);
            if (id is null || title is null || text is null) return null;
            return new SubmissionMessage(id, title, text, Text("buttonText", 80));
        }
        catch (JsonException) { return null; }
    }

    internal static async Task<SubmissionResponse> SubmitAsync(HttpClient http, string endpoint, string json,
        CancellationToken token = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new SubmissionResponse(false);
            string body = "";
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[MaxResponseBytes + 1];
            int read = 0;
            while (read < buffer.Length)
            {
                int next = await reader.ReadAsync(buffer.AsMemory(read, buffer.Length - read), timeout.Token).ConfigureAwait(false);
                if (next == 0) break;
                read += next;
            }
            if (read <= MaxResponseBytes) body = new string(buffer, 0, read);
            return new SubmissionResponse(true, body.Length > 0 ? ParseMessage(body) : null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new SubmissionResponse(false); }
    }
}
