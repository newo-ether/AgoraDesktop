using Agora.Storage;

namespace Agora.Execution;

internal sealed class ConversationTreeDeletion(RuntimeHost host, SqliteConversationStore store,
    AutomationStore automation, Action<string> stopLoop, Action<string> forgetDraft)
{
    internal async Task DeleteTreeAsync(StoredConversation expected, BranchDeletion? branch)
    {
        var parent = host.OpenConversation(expected.Id);
        await parent.ReserveGraphMaintenanceAsync().ConfigureAwait(false);
        var reserved = new List<ConversationRuntime>();
        bool deleted = false;
        try
        {
            if (store.ReadChatHeader(expected.Id) != expected || SqliteConversationStore.AgentParent(expected) != null)
                throw new InvalidOperationException("The conversation changed. Refresh before deleting.");
            if (branch != null && branch.Target.ConversationId != expected.Id)
                throw new InvalidOperationException("Deletion target belongs to another conversation.");
            branch?.CheckScope(store);
            var children = store.ReadAgents(expected.Id);
            var pending = new List<Task>();
            foreach (var child in children)
            {
                var session = host.OpenConversation(child.Id);
                var completion = await session.ReserveChildDeletionAsync(expected.Id).ConfigureAwait(false);
                reserved.Add(session);
                if (completion != null) pending.Add(completion);
            }
            foreach (var id in children.Select(c => c.Id).Append(expected.Id))
                if (automation.Loops.Any(l => l.ConversationId == id && l.Active)) stopLoop(id);
            await Task.WhenAll(pending).ConfigureAwait(false);
            deleted = await Task.Run(() => branch == null
                ? store.DeleteConversation(expected, localOnly: true)
                : branch.Commit(store)).ConfigureAwait(false);
            if (!deleted) throw new InvalidOperationException("Conversation already deleted.");
        }
        finally
        {
            try { await Task.WhenAll(reserved.Select(c => c.EndChildDeletionAsync(deleted))).ConfigureAwait(false); }
            finally
            {
                if (deleted) await FinishDeletionAsync([.. reserved, parent]).ConfigureAwait(false);
                else await parent.ReleaseGraphMaintenanceAsync().ConfigureAwait(false);
            }
        }
    }

    internal async Task FinishDeletionAsync(ConversationRuntime[] sessions)
    {
        try
        {
            foreach (var session in sessions) forgetDraft(session.ConversationId);
            await Task.Run(() =>
            {
                foreach (var session in sessions)
                    automation.RemoveTaskHistoryForConversation(session.ConversationId);
            }).ConfigureAwait(false);
        }
        finally { await host.RetireDeletedAsync(sessions).ConfigureAwait(false); }
    }
}
