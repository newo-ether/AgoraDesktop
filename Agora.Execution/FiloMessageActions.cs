using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agora.Storage;

namespace Agora.Execution;

internal sealed partial class FiloSession
{
    internal sealed record Actions(string MessageId, string Revision, bool Regenerate, bool Fork, bool Edit,
        bool Delete, int BranchIndex, int BranchCount, bool ForkConversation);

    // Agent chats have their own graph and mailbox, just like the selected parent chat.
    private static string? ActionVersion(DurableGraphSnapshot graph) =>
        graph.Runs.Any(run => run.IsLive) ? null : ChatPath.GraphRevision(graph);

    private static Actions? Describe(ChatPath path, StoredMessage row, string? version, bool configured)
    {
        if (row.Role is not (StoredMessageRole.Model or StoredMessageRole.User)) return null;
        string Revision() => Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(version + "/" + row.Id + "/" + row.Payload.Json)));
        // A summary is a standalone output, never a branch anchor. Regeneration
        // replaces it at the same ID and deletion must preserve its descendants.
        if (row.Id.StartsWith("compact_", StringComparison.Ordinal))
            return version != null && row.Role == StoredMessageRole.Model &&
                row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error
                ? new(row.Id, Revision(), configured, false, false, true, 0, 1, false) : null;
        var anchor = path.ActionAnchor(row);
        if (anchor == null) return null;
        var branches = path.Siblings(anchor);
        int index = branches.ToList().FindIndex(item => item.Id == anchor.Id);
        if (index < 0) return null;
        // A live path can display its sibling position but grants no mutation.
        // Both old and new clients reject an empty revision for dispatch.
        if (version == null) return branches.Count > 1
            ? new(row.Id, "", false, false, false, false, index, branches.Count, false) : null;
        var user = row.Role == StoredMessageRole.User;
        bool canDelete = anchor.ParentId != null || !ChatPath.BranchDeletesConversation(path.Graph, anchor.Id);
        return new(row.Id, Revision(), !user && configured, !user, user && configured, canDelete, index, branches.Count, path.Visible[^1].Id == row.Id);
    }

    private async Task<object> MessageActionAsync(DurableGraphSnapshot graph, JsonElement command, CancellationToken token,
        Action checkOwner)
    {
        var id = graph.Conversation.Id;
        var version = ActionVersion(graph) ?? throw new InvalidOperationException();
        var path = new ChatPath(graph);
        var target = path.Visible.Single(row => row.Id == Text(command, "messageId"));
        var action = Text(command, "action");
        var config = action is "edit" or "regenerate"
            ? runtime.ReadChatModels(graph.Conversation.ModelId, true).Configuration : null;
        checkOwner();
        var grant = Describe(path, target, version, config != null);
        if (grant == null || grant.Revision != Text(command, "revision")) throw new InvalidOperationException();
        if (target.Id.StartsWith("compact_", StringComparison.Ordinal))
        {
            var marker = new RemoteCompactTarget(target, version, checkOwner);
            if (action == "regenerate" && grant.Regenerate)
            {
                var replacement = await runtime.Compaction.RecompactRemoteAsync(marker, config!, token);
                var admitted = await ExecutionRun.RequireAdmissionAsync(replacement);
                return new { accepted = true, turnId = admitted.Identity.RunId };
            }
            if (action == "delete" && grant.Delete && await runtime.Compaction.DeleteRemoteAsync(marker, token))
                return new { accepted = true };
            throw new InvalidOperationException();
        }
        var anchor = path.ActionAnchor(target) ?? throw new InvalidOperationException();
        switch (action)
        {
            case "fork" when grant.Fork:
            case "forkConversation" when grant.ForkConversation:
                // The top menu clones the entire selected path, including final protocol rows.
                var fork = await runtime.Branches.ForkAsync(id, action == "fork" ? target.Id : null, token, version);
                return new { accepted = true, sessionId = fork.Id };
            case "edit" when grant.Edit:
            case "regenerate" when grant.Regenerate:
                token.ThrowIfCancellationRequested();
                var run = action == "edit"
                    ? await runtime.Branches.EditAsync(id, target, Text(command, "text")!, config!, CancellationToken.None, version)
                    : await runtime.Branches.RegenerateAsync(id, target, config!, CancellationToken.None, version);
                var accepted = await ExecutionRun.RequireAdmissionAsync(run);
                return new { accepted = true, turnId = accepted.Identity.RunId };
            case "delete" when grant.Delete:
                if (await runtime.Branches.DeleteAsync(id, anchor, graph.MessageSelections, token, version))
                    return new { accepted = true };
                break;
            case "next":
            case "previous":
                var index = grant.BranchIndex + (action == "next" ? 1 : -1);
                if (index < 0 || index >= grant.BranchCount) break;
                var sibling = path.Siblings(anchor)[index];
                if (await runtime.Branches.SelectAsync(id, anchor, sibling.Id, graph.MessageSelections, token, version))
                    return new { accepted = true, targetMessageId = sibling.Id };
                break;
        }
        throw new InvalidOperationException();
    }
}
