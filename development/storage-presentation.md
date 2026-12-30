# Storage reports and peer settings

## Product behavior

Opening Storage from the current Data page gathers a cancellable usage report.
Leave the existing distribution visible until the replacement is ready. A retired
page, busy archive transfer or closing window cannot start another scan. A scan
must not change the selected chat, recover runs or make any external file lookup
from message content. A hidden chat stays hidden. A family appears once with
its children's sizes and each referenced managed file counted once per family.

Peer settings display the current new-chat policy even while disconnected.
Restoring a window creates at most one peer service. Closing during restoration
disposes the result before publishing it. Navigation alone keeps the service alive.

## Interfaces and integration

- The Data page passes `ChatPresentation.ReadFootprints(out long mediaBytes,
  CancellationToken token)` to `StorageSettings`. It returns
  `IReadOnlyList<ConversationFootprint>`. Call it on the reporting worker.
  The out value counts the managed media directory, including unreferenced files.
  Propagate cancellation and I/O errors to the existing page owner.
- `SqliteConversationStore.ReadFootprints` retains both public overloads.
  `ConversationFootprintReader` receives the database and media paths, opens
  a separate read-only connection and uses one deferred transaction for message,
  run and conversation totals. File sizes are sampled separately. No write
  connection, application-wide lock or UI object enters this reader.
- `ConversationMediaReferences` recognizes typed attachment paths and generated
  preview twins for both accounting and reclamation. Only the store decides if
  deletion is allowed. Never interpret general text or tool arguments as paths.
- `DesktopRemoteServices.NewChatPolicy` reads the current policy on demand.
  `CreatePeerService()` binds the store and profile path on the existing
  background restore path. `PeerWindowSession` owns registration, unsubscribe
  and disposal. No implicit pairing, sharing or permission changes.

## Acceptance

Run `ConversationCleanupTests`, `SqliteSyncLifecycleTests` and `NewChatSyncTests`
with isolated stores. Check hidden rows, duplicate media, preview twins, rollback,
cancellation and retained peer settings. In the window suite, enter and leave
Data and peer settings during a pending read. An old completion cannot update
a replacement page. No schema or archive version changes are required.
