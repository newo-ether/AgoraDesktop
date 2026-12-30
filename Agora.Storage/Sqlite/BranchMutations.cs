using Microsoft.Data.Sqlite;
using static Agora.Storage.BranchRules;
using static Agora.Storage.ConversationMediaReferences;
using static Agora.Storage.ConversationRows;
using static Agora.Storage.GraphWrites;
using static Agora.Storage.SqliteStatements;
using static Agora.Storage.SyncDetails;

namespace Agora.Storage;

internal static class BranchMutations
{
    internal static void RemoveBranches(Microsoft.Data.Sqlite.SqliteTransaction transaction, string conversationId,
        List<StoredMessage> messages, List<StoredRun> runs, HashSet<string> removed,
        string? parentId, long at, HashSet<string> media)
    {
        foreach (var row in messages)
            if (removed.Contains(row.Id)) ReadMessageMedia(row.Payload.Element, media);
        var emptyRuns = FindEmptyRuns(messages, runs, removed);
        var repaired = RepairMessageSelections(ReadSelections(transaction, SelectionKind.Message, conversationId), messages, removed);
        Execute(transaction, "DELETE FROM message_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in repaired) WriteSelection(transaction, SelectionKind.Message, conversationId, edge);
        var runEdges = RepairRunSelections(ReadSelections(transaction, SelectionKind.Run, conversationId), runs, emptyRuns);
        Execute(transaction, "DELETE FROM run_selections WHERE conversation_id=$c", ("$c", conversationId));
        foreach (var edge in runEdges) WriteSelection(transaction, SelectionKind.Run, conversationId, edge);
        Execute(transaction, "PRAGMA defer_foreign_keys=ON");
        foreach (var id in removed) Execute(transaction, "DELETE FROM messages WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        EraseStaleSyncDetails(transaction, conversationId);
        foreach (var id in emptyRuns) Execute(transaction, "DELETE FROM runs WHERE conversation_id=$c AND id=$id", ("$c", conversationId), ("$id", id));
        var survivingRuns = runs.Where(run => !emptyRuns.Contains(run.Id)).ToArray();
        var replacement = repaired.SingleOrDefault(edge => edge.ParentId == parentId)?.ChildId;
        if (replacement is not null) SelectRunAncestry(transaction, survivingRuns, messages.Single(row => row.Id == replacement).RunId);
        TouchTree(transaction, conversationId, at, true);
    }

    internal static void SelectRunAncestry(SqliteTransaction transaction, IReadOnlyList<StoredRun> rows, string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            if (!seen.Add(id)) throw new InvalidDataException("Run ancestry is cyclic.");
            var run = rows.Single(value => value.Id == id);
            WriteSelection(transaction, SelectionKind.Run, run.ConversationId, new(run.ParentRunId, run.Id));
            if (run.ParentRunId is null) return;
            id = run.ParentRunId;
        }
    }

    internal static void ValidateNativeGraph(SqliteTransaction transaction)
    {
        using (var command = Command(transaction, "PRAGMA foreign_key_check"))
        using (var reader = command.ExecuteReader())
            if (reader.Read()) throw new InvalidDataException("Native graph has a missing or foreign parent.");
        // Reject an orphan, nested or self-owned agent before exposing the imported graph.
        if (ScalarLong(transaction, """
            SELECT EXISTS(SELECT 1 FROM conversations c
              LEFT JOIN conversations p ON p.id=json_extract(c.payload,'$.parentConversationId')
              WHERE json_extract(c.payload,'$.origin')='subagent'
                AND (p.id IS NULL OR json_type(c.payload,'$.parentConversationId') IS NOT 'text'
                     OR json_extract(p.payload,'$.origin')='subagent'))
            """) != 0) throw new InvalidDataException("Native subagent has a missing or nested parent.");
        foreach (string table in new[] { "messages", "runs" })
        {
            string parent = table == "messages" ? "parent_id" : "parent_run_id";
            if (ScalarLong(transaction, $"""
                WITH RECURSIVE ancestry(id,parent) AS (
                    SELECT id,{parent} FROM {table} WHERE {parent} IS NOT NULL
                    UNION SELECT a.id,t.{parent} FROM ancestry a JOIN {table} t ON t.id=a.parent WHERE t.{parent} IS NOT NULL
                ) SELECT count(*) FROM ancestry WHERE id=parent
                """) != 0) throw new InvalidDataException("Native graph ancestry is cyclic.");
        }
        foreach (string table in new[] { "message_selections", "run_selections" })
        {
            string rows = table == "message_selections" ? "messages" : "runs";
            string parent = table == "message_selections" ? "parent_id" : "parent_run_id";
            if (ScalarLong(transaction, $"SELECT count(*) FROM {table} s JOIN {rows} r ON r.id=s.child_id WHERE r.{parent} IS NOT s.parent_id") != 0)
                throw new InvalidDataException("Native selection is not a structural edge.");
        }
    }
}
