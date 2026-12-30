using Microsoft.Data.Sqlite;

namespace Agora.Storage;

public sealed record HistoryMessage(string Id, string RunId, long RunSequence, StoredMessageRole Role,
    StoredMessageStatus Status, long Timestamp, string Text, string? Error, string? ErrorCode);
public sealed record HistoryBranch(string Title, int Total, IReadOnlyDictionary<string, HistoryMessage> Messages);
public sealed record HistoryHit(string ConversationId, string MessageId, string Text, StoredMessageRole Role);
public sealed record HistoryFilter(string? Conversation = null, string? Exclude = null, StoredMessageRole? Role = null,
    long After = long.MinValue, long Before = long.MaxValue);

internal sealed class ConversationHistoryReader(string dataSource)
{
    // Keep large attachment payloads and off-branch content out of the history projection.
    // The selected child wins. Otherwise use the oldest timestamp then ID, as in SelectedMessages.
    private const string SelectedHistory = """
        WITH RECURSIVE ranked AS MATERIALIZED (
            SELECT m.conversation_id AS cid, m.id, m.parent_id,
              row_number() OVER (PARTITION BY m.conversation_id, m.parent_id
                ORDER BY CASE WHEN s.child_id=m.id THEN 0 ELSE 1 END,
                  CASE WHEN m.id GLOB 'tool_*' OR m.id GLOB 'result_*' THEN 1 ELSE 0 END, m.timestamp, m.id) AS choice
            FROM messages m
            JOIN conversations c ON c.id=m.conversation_id
            LEFT JOIN message_selections s ON s.conversation_id=m.conversation_id
              AND ifnull(s.parent_id,'')=ifnull(m.parent_id,'')
            WHERE ($conversation IS NULL OR m.conversation_id=$conversation)
              AND c.id NOT IN sync_hidden
              AND ($exclude IS NULL OR m.conversation_id<>$exclude)
              AND (ifnull(json_extract(c.payload,'$.origin'),'')<>'subagent'
                   OR ($owner IS NOT NULL AND json_extract(c.payload,'$.parentConversationId')=$owner))
        ), selected(cid,id,position) AS (
            SELECT cid,id,0 FROM ranked WHERE parent_id IS NULL AND choice=1
            UNION ALL
            SELECT r.cid,r.id,s.position+1 FROM selected s JOIN ranked r
              ON r.cid=s.cid AND r.parent_id=s.id AND r.choice=1
        )
        """;
    private const string Visible = """
        FROM selected s JOIN messages m ON s.cid=m.conversation_id AND s.id=m.id
        WHERE m.role IN (0,1) AND m.id NOT GLOB 'tool_*' AND m.id NOT GLOB 'result_*' AND m.id NOT GLOB 'compact_*'
            AND (m.role<>0 OR NOT EXISTS (SELECT 1 FROM json_each(m.payload,'$.segments') part
                WHERE part.type='object' AND json_type(part.value,'$.toolResult') IS NOT NULL))
        """;

    private static SqliteCommand HistoryCommand(SqliteConnection db, HistoryFilter filter, string? owner = null)
    {
        var command = db.CreateCommand();
        command.Parameters.AddWithValue("$conversation", (object?)filter.Conversation ?? DBNull.Value);
        command.Parameters.AddWithValue("$exclude", (object?)filter.Exclude ?? DBNull.Value);
        command.Parameters.AddWithValue("$owner", (object?)owner ?? DBNull.Value);
        return command;
    }

    internal IReadOnlyList<HistoryHit> SearchHistory(string query, int limit, HistoryFilter filter,
        Func<string, bool> citationMatches, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0) return [];
        token.ThrowIfCancellationRequested();
        using var db = HistoryDatabase.Open(dataSource);
        db.CreateFunction<string, bool>("citation_matches", payload => !token.IsCancellationRequested && citationMatches(payload));
        using var command = HistoryCommand(db, filter);
        command.CommandText = $"""
            {SelectedHistory}
            SELECT s.cid,m.id,json_extract(m.payload,'$.text'),m.role
            {Visible}
              AND ($role IS NULL OR m.role=$role) AND m.timestamp>=$after AND m.timestamp<$before
              AND (instr(lower(json_extract(m.payload,'$.text')),lower($query))>0
                  OR (instr(m.payload,'citation')>0 AND citation_matches(m.payload)))
            ORDER BY m.timestamp DESC,m.id DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$role", filter.Role is null ? DBNull.Value : (int)filter.Role.Value);
        command.Parameters.AddWithValue("$query", query);
        command.Parameters.AddWithValue("$after", filter.After);
        command.Parameters.AddWithValue("$before", filter.Before);
        command.Parameters.AddWithValue("$limit", limit);
        using var rows = command.ExecuteReader();
        var hits = new List<HistoryHit>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            hits.Add(new(rows.GetString(0), rows.GetString(1), Text(rows, 2) ?? "", (StoredMessageRole)rows.GetInt32(3)));
        }
        return hits;
    }

    internal HistoryBranch? ReadSelectedHistory(string conversation, string? owner, CancellationToken token,
        Func<IReadOnlyList<string>, IEnumerable<string>> page)
    {
        token.ThrowIfCancellationRequested();
        using var db = HistoryDatabase.Open(dataSource);
        using var tx = db.BeginTransaction(deferred: true);
        using var command = HistoryCommand(db, new HistoryFilter(conversation), owner);
        command.Transaction = tx;
        command.CommandText = """
            SELECT title FROM conversations WHERE id=$conversation AND id NOT IN sync_hidden
               AND (ifnull(json_extract(payload,'$.origin'),'')<>'subagent'
                  OR ($owner IS NOT NULL AND json_extract(payload,'$.parentConversationId')=$owner))
            """;
        if (command.ExecuteScalar() is not string title) return null;
        command.CommandText = $"{SelectedHistory}\nSELECT m.id\n{Visible} ORDER BY s.position";
        var ids = new List<string>();
        using (var topology = command.ExecuteReader())
            while (topology.Read())
            {
                token.ThrowIfCancellationRequested();
                ids.Add(topology.GetString(0));
            }
        // Resolve the cursor and merged windows against this snapshot before reading any message bodies.
        var selected = page(ids).Distinct(StringComparer.Ordinal).Take(200).ToArray();
        if (selected.Except(ids, StringComparer.Ordinal).Any())
            throw new InvalidDataException("The requested page is outside the selected conversation branch.");
        var result = new Dictionary<string, HistoryMessage>(StringComparer.Ordinal);
        if (selected.Length > 0)
        {
            command.CommandText = """
                SELECT m.id,m.run_id,m.run_sequence,m.role,m.status,m.timestamp,json_extract(m.payload,'$.text'),
                    json_extract(m.payload,'$.error'),json_extract(m.payload,'$.errorCode')
                FROM messages m WHERE m.conversation_id=$conversation AND m.id IN (SELECT value FROM json_each($ids))
                """;
            command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(selected));
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = rows.GetString(0);
                result.Add(id, new(id, rows.GetString(1), rows.GetInt64(2), (StoredMessageRole)rows.GetInt32(3),
                    (StoredMessageStatus)rows.GetInt32(4), rows.GetInt64(5), Text(rows, 6) ?? "", Text(rows, 7), Text(rows, 8)));
            }
        }
        return new(title, ids.Count, result);
    }

    private static string? Text(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetString(index);
}

internal static class HistoryDatabase
{
    internal static SqliteConnection Open(string dataSource)
    {
        var reader = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dataSource, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
        }.ToString());
        reader.Open();
        return reader;
    }
}
