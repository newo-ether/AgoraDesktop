namespace Agora.Storage;

// Persist the notification decision on the exact turn. Another run may already
// be active when a remote client reads the last completed turn.
internal static class RunCompletionSql
{
    internal const string Finish = """
        UPDATE runs SET status=$status,active_slot=NULL,checkpoint_at=max(checkpoint_at,$at),ended_at=$at,end_reason=$reason,
            payload=CASE WHEN $silent THEN json_set(payload,'$.silentCompletion',json('true')) ELSE payload END
        WHERE id=$id AND conversation_id=$c AND current_pass=$pass AND active_slot=1
        """;

    internal const string ReadHeads = """
        SELECT i.key,
            (SELECT id FROM runs WHERE conversation_id=i.value AND active_slot=1),
            done.id, json_type(done.payload, '$.silentCompletion') IS 'true'
        FROM json_each($ids) i
        LEFT JOIN runs done ON done.id=(
            SELECT id FROM runs WHERE conversation_id=i.value AND active_slot IS NULL
            ORDER BY started_at DESC,id DESC LIMIT 1)
        """;
}
