using System.Text.Json;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    private async Task<object> RemoveQueuedAsync(string id, JsonElement command, CancellationToken token, Action checkOwner)
    {
        checkOwner();
        var queueId = Text(command, "queueId");
        // Dispatch has already read op and id. Require exactly these three
        // distinct properties so duplicates and upload handles cannot ride along.
        if (string.IsNullOrWhiteSpace(id) || !Guid.TryParseExact(queueId, "N", out _) ||
            command.EnumerateObject().Count() != 3) throw new InvalidDataException();
        if (ReadChatHeader(id) == null) throw new InvalidOperationException();

        var conversation = runtime.Host.OpenConversation(id);
        checkOwner();
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, runtime.RemoteServices.Stopping);
        if (!await conversation.RemoveManualQueuedAsync(queueId, admission.Token)) throw new InvalidOperationException();
        return new { accepted = true };
    }
}
