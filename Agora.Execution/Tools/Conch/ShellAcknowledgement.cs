using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Bound to the authenticated client which originally returned this terminal result.
// A later settings change must never redirect this acknowledgement to a new device.
internal sealed record ShellAcknowledgement(ConchClient Client, string JobId)
{
    internal static AgentToolResult Attach(ConchClient client, AgentToolResult result)
    {
        if (JsonNode.Parse(result.Content) is not JsonObject obj) return result;
        var nested = obj["result"] as JsonObject;
        string? state = (nested?["state"] ?? obj["state"])?.GetValue<string>();
        string? id = (obj["job_id"] ?? nested?["job_id"])?.GetValue<string>();
        if (state is not ("succeeded" or "failed" or "timed_out" or "stopped" or "interrupted") ||
            string.IsNullOrWhiteSpace(id)) return result;
        return result with { ShellReceipt = new(client, id) };
    }

    internal async Task SendAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { await Client.PostAsync("/jobs/ack", new(JsonSerializer.Serialize(new { job_id = JobId })), timeout.Token).ConfigureAwait(false); }
        catch (Exception) { /* Already durable. A missing retention hint does not invalidate the tool round. */ }
    }
}
