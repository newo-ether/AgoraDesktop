# Conversation storage boundaries

## Behavior and compatibility

A desktop conversation has one durable graph. Keep all existing store entry
points, return shapes, SQLite schema and backup format. The visible branch,
hidden sync roots, subagent ownership, tool receipts, plan deltas, Stop and
restart semantics must stay identical. An invalid action must leave both the
graph and its selection untouched. A failed migration must not publish a
partially upgraded database.

## Interfaces and ownership

- [SqliteConversationStore](../Agora.Storage/Sqlite/SqliteConversationStore.cs)
  owns the writer connection, gate, transaction lifetime and commit notifications.
  Never pass the store to helpers. Keep the existing lock order. The recovery
  coordinator borrows the same gate. A reader never upgrades its transaction.
- Schema initialization owns connection setup, pre-migration backups, exact DDL
  validation, integrity checks and WAL activation. Activate WAL only after
  validation and commit. Keep unsupported and unversioned databases fail-closed.
- History and text search open independent read-only connections. They receive
  the data source and query inputs. Keep the cursor and the requested rows on
  the same snapshot. Cancellation must release native readers and callbacks.
  Remote catalog queries instead borrow the writer under its existing gate.
- Operations on the durable graph must read the expected branch, active run
  and pass in the same transaction as any mutation. Validate proposed rows
  before publishing. Use typed rows and explicit selection kinds, with SQL and
  writable resources confined to the storage layer. Keep standalone decisions
  free of database access, clocks, logging, mutable process state and callbacks
  that commit or publish.
- Sync metadata, message detail and trace compatibility are separate decisions.
  Keep wire spelling, canonical ordering, size limits and exact comparison rules.
  A projection never grants a peer access or accepts an unvalidated file path.
  Writes and grant checks stay in the owning transaction.

## Where to implement changes

| Concern | Entry and rule |
| --- | --- |
| Opening an existing profile | [ConversationSchema.Open](../Agora.Storage/Sqlite/ConversationSchema.cs) performs backup, checks and migration before returning a usable connection. |
| History and catalog | [ConversationHistoryReader](../Agora.Storage/Sqlite/SqliteConversationHistory.cs) and [SelectedTextReader](../Agora.Storage/Sqlite/SqliteConversationSearch.cs) share the independent read-only factory. [RemoteCatalogReader](../Agora.Storage/Sqlite/SqliteRemoteCatalog.cs) performs targeted lookups. |
| Selection and graph predicates | [BranchRules](../Agora.Storage/Sqlite/BranchRules.cs) validates ancestor chains and repairs edges. Use the closed selection kind in the store for both reads and writes. |
| Admission and tools | The [admission transaction](../Agora.Storage/Sqlite/SqliteConversationAdmission.cs) loads the compacted suffix. [InputPlanSnapshot](../Agora.Storage/Sqlite/InputPlanSnapshot.cs) computes only the new input delta. [ToolRoundPolicy](../Agora.Storage/Sqlite/ToolRoundPolicy.cs) pairs calls, assigns sequence numbers and checks exact replays. |
| Compound settings | [ConversationSettingsEdit](../Agora.Storage/Sqlite/ConversationSettingsEdit.cs) prepares an edit against the current row. [Conversation actions](../Agora.Storage/Sqlite/SqliteConversationBranches.cs) check live ownership before publishing a single update. Omit the model column when no model change was requested. |
| Inbound sync | [SyncHistoryPolicy](../Agora.Storage/Sqlite/SyncHistoryPolicy.cs) validates identities and ancestry. [SyncImportPlan](../Agora.Storage/Sqlite/SyncImportPlan.cs) compares immutable history, translates linked details and proposes missing selections. Only [ApplySync](../Agora.Storage/Sqlite/SqliteConversationSyncApply.cs) decides whether to accept and commit the import. |
| Cross-device compatibility | [SyncMetadata](../Agora.Storage/Sqlite/SyncMetadata.cs) owns metadata clocks and encoding. [SyncMessageDetails](../Agora.Storage/Sqlite/SyncMessageDetails.cs), [SyncTraceCompatibility](../Agora.Storage/Sqlite/SyncTraceCompatibility.cs) and [SyncWireFacts](../Agora.Storage/Sqlite/SyncWireFacts.cs) own typed detail mapping, prior trace recognition and immutable facts. |
| Cached projections | Each store has one [SyncProjectionCache](../Agora.Storage/Sqlite/SqliteSyncProjection.cs). Reuse and publication require the caller’s active transaction. Verify ticket invalidation on rollback, same-connection edits and external writers. |

## Extension and verification

Choose an existing query, decision or transaction owner before writing code.
Add an independent type for a new responsibility. Do not add another store
partial. Preserve public callers and add focused tests for behavior changes.
For new writes cover rejection, rollback, replay and ownership races. Compare
the previous and current API surface and schema, run storage, automation,
sync, archive, history, media, remote and conversation tests, then verify
the release build and architecture inventory. Keep this contract and the
root architecture map current whenever a boundary moves.
