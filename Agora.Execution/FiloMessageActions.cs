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
        graph.Runs.Any(run => run.IsLive) ? null : DesktopRuntime.GraphRevision(graph);

    private static Actions? Describe(DurableGraphSnapshot graph, IReadOnlyList<StoredMessage> selected,
        StoredMessage row, string? version, bool configured)
    {
        if (version == null || row.Role is not (StoredMessageRole.Model or StoredMessageRole.User)) return null;
        var anchor = DesktopRuntime.MessageActionAnchor(selected, row);
        if (anchor == null) return null;
        var branches = DesktopRuntime.MessageBranches(graph, anchor);
        int index = branches.ToList().FindIndex(item => item.Id == anchor.Id);
        if (index < 0) return null;
        var user = row.Role == StoredMessageRole.User;
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version + "/" + row.Id + "/" + row.Payload.Json)));
        bool canDelete = anchor.ParentId != null || !DesktopRuntime.BranchDeletesConversation(graph, anchor.Id);
        return new(row.Id, revision, !user && configured, !user, user && configured, canDelete, index, branches.Count, selected[^1].Id == row.Id);
    }

    private async Task<object> MessageActionAsync(DurableGraphSnapshot graph, JsonElement command, CancellationToken token)
    {
        var id = graph.Conversation.Id;
        var version = ActionVersion(graph) ?? throw new InvalidOperationException();
        var selected = DesktopRuntime.SelectedMessages(graph).Where(DesktopRuntime.IsVisibleMessage).ToArray();
        var target = selected.Single(row => row.Id == Text(command, "messageId"));
        var config = runtime.ReadChatModels(graph.Conversation.ModelId, true).Configuration;
        var grant = Describe(graph, selected, target, version, config != null);
        if (grant == null || grant.Revision != Text(command, "revision")) throw new InvalidOperationException();
        var anchor = DesktopRuntime.MessageActionAnchor(selected, target)!;
        var action = Text(command, "action");
        switch (action)
        {
            case "fork" when grant.Fork:
            case "forkConversation" when grant.ForkConversation:
                // The top menu clones the entire selected path, including final protocol rows.
                var fork = await runtime.ForkConversationAsync(id, action == "fork" ? target.Id : null, token, version);
                return new { accepted = true, sessionId = fork.Id };
            case "edit" when grant.Edit:
            case "regenerate" when grant.Regenerate:
                token.ThrowIfCancellationRequested();
                var run = action == "edit"
                    ? await runtime.EditMessageAsync(id, target, Text(command, "text")!, config!, CancellationToken.None, version)
                    : await runtime.RegenerateAsync(id, target, config!, CancellationToken.None, version);
                if (run == null || !await run.Acceptance) throw new InvalidOperationException();
                return new { accepted = true, turnId = run.Identity.RunId };
            case "delete" when grant.Delete:
                if (await runtime.DeleteBranchAsync(id, anchor, graph.MessageSelections, token, version))
                    return new { accepted = true };
                break;
            case "next":
            case "previous":
                var index = grant.BranchIndex + (action == "next" ? 1 : -1);
                if (index < 0 || index >= grant.BranchCount) break;
                var sibling = DesktopRuntime.MessageBranches(graph, anchor)[index];
                if (await runtime.SelectBranchAsync(id, anchor, sibling.Id, graph.MessageSelections, token, version))
                    return new { accepted = true, targetMessageId = sibling.Id };
                break;
        }
        throw new InvalidOperationException();
    }
}
