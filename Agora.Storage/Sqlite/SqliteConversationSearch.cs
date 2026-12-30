using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record SelectedTextRow(string ChatId, string Title, string? MessageId, string Text, int Role = 0);

internal sealed class SelectedTextReader(string dataSource)
{
    // Walk one selected branch at a time in an independent read snapshot. Keep title-only
    // hits, hidden tool rows, and off-branch payloads out of the chat runtime.
    internal IEnumerable<SelectedTextRow> ReadSelectedText(string? conversation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var iterator = ProjectSelectedText(conversation, token).GetEnumerator();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!iterator.MoveNext()) yield break;
            }
            catch (SqliteException error) when (error.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
            {
                throw new OperationCanceledException("Text search was cancelled.", error, token);
            }
            yield return iterator.Current;
        }
    }

    private IEnumerable<SelectedTextRow> ProjectSelectedText(string? conversation, CancellationToken token)
    {
        using var db = HistoryDatabase.Open(dataSource);
        using var interruption = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var transaction = db.BeginTransaction(deferred: true);
        using var catalog = db.CreateCommand();
        catalog.Transaction = transaction;
        // Android ChatSearchDao.HISTORY_MESSAGE_ELIGIBILITY: a subagent conversation is not
        // searchable history, so its parent stands in for it.
        catalog.CommandText = conversation == null
            ? "SELECT id,title FROM conversations WHERE id NOT IN sync_hidden AND ifnull(json_extract(payload,'$.origin'),'')<>'subagent' ORDER BY last_updated DESC,id"
            : "SELECT id,title FROM conversations WHERE id=$id AND id NOT IN sync_hidden";
        if (conversation != null) catalog.Parameters.AddWithValue("$id", conversation);

        using var branch = db.CreateCommand();
        branch.Transaction = transaction;
        branch.CommandText = """
            WITH RECURSIVE ranked AS MATERIALIZED (
                SELECT m.id,m.parent_id,row_number() OVER (
                    PARTITION BY m.parent_id ORDER BY CASE WHEN s.child_id=m.id THEN 0 ELSE 1 END,
                        CASE WHEN m.id GLOB 'tool_*' OR m.id GLOB 'result_*' THEN 1 ELSE 0 END,m.timestamp,m.id
                ) AS choice
                FROM messages m LEFT JOIN message_selections s
                  ON s.conversation_id=m.conversation_id AND ifnull(s.parent_id,'')=ifnull(m.parent_id,'')
                WHERE m.conversation_id=$chat
            ), selected(id,position) AS (
                SELECT id,0 FROM ranked WHERE parent_id IS NULL AND choice=1
                UNION ALL
                SELECT r.id,s.position+1 FROM selected s JOIN ranked r ON r.parent_id=s.id AND r.choice=1
            )
            SELECT m.id,coalesce(json_extract(m.payload,'$.text'),''),m.role
            FROM selected s JOIN messages m ON m.id=s.id AND m.conversation_id=$chat
            WHERE m.id NOT GLOB 'tool_*' AND m.id NOT GLOB 'result_*' AND m.id NOT GLOB 'compact_*'
              AND m.role IN (0,1)
              AND (m.role<>0 OR NOT EXISTS (
                SELECT 1 FROM json_each(m.payload,'$.segments') part
                WHERE CASE WHEN part.type='object' THEN json_type(part.value,'$.toolResult') IS NOT NULL END))
            ORDER BY s.position
            """;
        var id = branch.Parameters.Add("$chat", SqliteType.Text);
        using var chats = catalog.ExecuteReader();
        while (chats.Read())
        {
            token.ThrowIfCancellationRequested();
            string chat = chats.GetString(0);
            string title = chats.GetString(1);
            yield return new(chat, title, null, "");
            id.Value = chat;
            using var rows = branch.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return new(chat, title, rows.GetString(0), rows.GetString(1), rows.GetInt32(2));
            }
        }
    }
}
