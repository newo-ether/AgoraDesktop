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
  is the public composition and lifetime boundary. [ConversationWriter](../Agora.Storage/Sqlite/ConversationWriter.cs)
  owns one connection, one gate and commit notifications. A transaction owner
  holds that gate across its existing read, validation, write and commit.
  Never pass the store to helpers. Keep the existing lock order. Recovery
  borrows the same gate. A reader never upgrades its transaction. A failed
  observer is isolated after commit. The diagnostic records only the exception
  type, never chat content, peer IDs, paths or the original exception message.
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

## Transaction ownership

The former store partials become internal collaborators scoped to a single
open profile. Preserve the existing public signatures and nested result and
exception types. No schema, package, protocol or user-visible behavior changes.
No new store partials or service locator. A new operation belongs to the
smallest owner that can enforce its transaction and authorization boundary.

- [SqliteStatements](../Agora.Storage/Sqlite/SqliteStatements.cs) binds commands
  to the supplied live transaction. [ConversationRows](../Agora.Storage/Sqlite/ConversationRows.cs)
  reads the graph and [GraphWrites](../Agora.Storage/Sqlite/GraphWrites.cs) writes
  rows. Neither starts or commits a transaction. Agent receipts, branch
  changes, binding comparisons, trace upgrades and media rows use the same
  rule. Do not call an independent store read to revalidate a pending write.
- Draft epochs and the per-device new-chat policy belong to DraftTransactions.
  Admission checks scope and consumes the matching draft inside the graph
  write. MediaRetention protects queued input and staged imports. A text-only
  queued item still prevents lifecycle changes. [ConversationDeletion](../Agora.Storage/Sqlite/ConversationDeletion.cs)
  stages graph deletion and returns cleanup to the owning transaction. Only
  after commit may it forget epochs, release queues and reclaim files.
- CheckpointTransactions owns pass checks, tool rounds and terminal writes.
  AgentRows participates in the exact same transaction. Preserve receipt
  replay and cancellation semantics. AutomationTransactions and
  ArchiveTransactions keep their original transaction and attachment scopes.
- [SyncCapture](../Agora.Storage/Sqlite/SyncCapture.cs) owns one projection cache.
  Hashing and file preparation remain outside the writer gate. SyncSharing
  and SyncImports each recheck the grant and graph in their own transaction.
  Only after commit may an imported file become a recent-media result.
  Failed imports clean up unretained files. [SyncMetadataRows](../Agora.Storage/Sqlite/SyncMetadataRows.cs)
  uses the injected clock for wall and elapsed time. SyncLifecycle preserves
  the existing ordering of expiration, pending work checks and family cleanup.

## Where to implement changes

| Concern | Entry and rule |
| --- | --- |
| Opening an existing profile | [ConversationSchema.Open](../Agora.Storage/Sqlite/ConversationSchema.cs) performs backup, checks and migration before returning a usable connection. |
| History and catalog | [ConversationHistoryReader](../Agora.Storage/Sqlite/SqliteConversationHistory.cs) and [SelectedTextReader](../Agora.Storage/Sqlite/SqliteConversationSearch.cs) share the independent read-only factory. [RemoteCatalogReader](../Agora.Storage/Sqlite/SqliteRemoteCatalog.cs) performs targeted lookups. |
| Selection and graph predicates | [BranchRules](../Agora.Storage/Sqlite/BranchRules.cs) validates ancestor chains and repairs edges. Use the closed selection kind in the store for both reads and writes. |
| Admission and tools | The [admission transaction](../Agora.Storage/Sqlite/SqliteConversationAdmission.cs) loads the compacted suffix. [InputPlanSnapshot](../Agora.Storage/Sqlite/InputPlanSnapshot.cs) computes only the new input delta. [ToolRoundPolicy](../Agora.Storage/Sqlite/ToolRoundPolicy.cs) pairs calls, assigns sequence numbers and checks exact replays. |
| Compound settings | [ConversationSettingsEdit](../Agora.Storage/Sqlite/ConversationSettingsEdit.cs) prepares an edit against the current row. [Conversation edits](../Agora.Storage/Sqlite/ConversationEdits.cs) check live ownership before publishing a single update. Omit the model column when no model change was requested. |
| Inbound sync | [SyncHistoryPolicy](../Agora.Storage/Sqlite/SyncHistoryPolicy.cs) validates identities and ancestry. [SyncImportPlan](../Agora.Storage/Sqlite/SyncImportPlan.cs) compares immutable history, translates linked details and proposes missing selections. Only [ApplySync](../Agora.Storage/Sqlite/SqliteConversationSyncApply.cs) decides whether to accept and commit the import. |
| Cross-device compatibility | [SyncMetadata](../Agora.Storage/Sqlite/SyncMetadata.cs) owns metadata clocks and encoding. [SyncMessageDetails](../Agora.Storage/Sqlite/SyncMessageDetails.cs), [SyncTraceCompatibility](../Agora.Storage/Sqlite/SyncTraceCompatibility.cs) and [SyncWireFacts](../Agora.Storage/Sqlite/SyncWireFacts.cs) own typed detail mapping, prior trace recognition and immutable facts. |
| Cached projections | Each store has one [SyncProjectionCache](../Agora.Storage/Sqlite/SqliteSyncProjection.cs). Reuse and publication require the caller’s active transaction. Verify ticket invalidation on rollback, same-connection edits and external writers. |

## Extension and verification

Choose an existing query, decision or transaction owner before writing code.
Add an independent type for a new responsibility. Do not add another store
partial. Preserve public callers and add focused tests for behavior changes.
For new writes cover rejection, rollback, replay and ownership races.
[ConversationWriterTests](../Agora.Runtime.Tests/Storage/ConversationWriterTests.cs)
injects failures during draft consumption and deletion. It also verifies
post-commit publication through an independent reader and observer isolation. Compare
the previous and current API surface and schema, run storage, automation,
sync, archive, history, media, remote and conversation tests, then verify
the release build and architecture inventory. Keep this contract and the
root architecture map current whenever a boundary moves.
