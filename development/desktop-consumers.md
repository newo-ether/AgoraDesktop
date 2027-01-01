# Desktop consumer capabilities

## Audit and compatibility

The frozen comparison is Desktop `3a4dbae`. MainWindow used the runtime in
construction, editor and queue lifetime, settings routing, message rendering,
selection, prompts and exit. The window owns the profile lifetime. An individual
control or background continuation must not receive that authority. Count stored
references separately from construction-time bindings, static pure functions
and compatibility constructors. Compile both real callers and synthetic
fixtures against the same contracts.

Keep existing public constructors and methods callable. Do not move transaction
boundaries, invent a second event source, duplicate a draft writer, or introduce
a service locator. The assembly boundary may expose a narrow capability when
multiple callers actually need it. For a single operation prefer a method group.

## Mounted and background owners

- ChatComposer mounts an editor and listens to draft changes and save failures.
  Configure media preparation at composition time. Keep a single editor per
  mount and retire the outgoing editor before reading the incoming one.
- ComposerSession uses the existing ComposerCommands, writer, import lifetime and
  durable owner epoch. An old mount cannot publish a delayed read, submit a
  replacement draft or transfer another editor's new-chat text. All pending edits
  are frozen before owner transfer. Cancellation after admission belongs to the
  mailbox. Existing compatibility constructors bind these capabilities once.
- Native file pickers, paste and drag operations receive the mounted editor.
  Reuse its owner and captured epoch for the conditional append. A deleted or
  replaced draft must not accept an earlier pick even when its owner string is
  reused. Leaving a page after a valid import starts still permits that owner's
  transfer to finish. Clipboard streams and files share the existing staging
  transaction and cleanup. A stale mount is ignored before any local file read.
- Composer tools use a typed session-control contract instead of maintaining
  a second record of function pointers. The drawer may pin, rename, title,
  search and delete through existing authenticated commands. After a successful
  local deletion, reload the catalog for the current selection even if the
  deleted chat was covered. Clear only a still-selected deleted family. Neither contract
  exposes connection, settings-store or shutdown ownership.
- ComposerQueue observes a factory for a single owner. ComposerQueueWatch retains
  the selected mailbox, retires its invalidation callback on disposal and uses
  the expected run ID for Stop. Selection changes do not create a replacement
  runtime or another watch for the same mounted owner.
- ChatPresentation reads the selected graph and catalog, receives invalidations,
  patches and reply completion, and acknowledges only the current conversation.
  Its lease never authorizes draft writes or arbitrary graph mutations. Remove
  subscriptions from the same sources on disposal.
- PeerWindowSession receives the pairing factory, current policy, publication
  callback and ordered chat catalog. Keep publication before resume. Unsubscribe
  and unpublish before disposal. Close still drains accepted actions and rejects
  a delayed restoration. UiText reads only language selection.

## Storage and shell

Use typed contracts on the same SqliteConversationStore or pass a single method
group. Snapshot, header and history reads do not grant mutation. A draft text
writer cannot change attachments or move a draft. Media preparation requires
an expected owner epoch and its own reservation, without text or queue admission.
Only the command owner may transfer the draft, and run admission still consumes
the frozen draft in its original store transaction. Preserve cancellation,
post-commit notifications, ordering and retry behavior. Cross-domain owners that
coordinate import, recovery or synchronization retain their real dependencies
when separating calls would split transaction or authority checks.

The MainWindow constructor assembles the existing page owners and service
bindings. Keep persistent access scoped to rendering, navigation, admission and
exit. Register settings page factories at composition time with the current
page and domain-specific services. Keep a single session for editors with
unsaved state, and honor overlay, page ownership and dismissal guards. No
settings page may resolve arbitrary runtime services.

## Resource ownership

RuntimeShutdown publishes the same completion to concurrent and reentrant
callers before starting any work. Invoke cleanup outside the publication lock.
The stopping state changes once, before remote listeners are drained. Preserve
the existing failure aggregation and release order. A borrowed HTTP client
belongs to the caller. DesktopNetwork owns the default client and lazily binds
the same proxy settings for its web clients. Title preferences are read afresh
by ChatTitleService on each request. Finalize the title request through the selected
model transport so account authentication and Responses input conversion match
chat. Use no chat session header or tool declarations. A successful tool-only
first reply permits a title from the initial user text alone.

## Ownership after the change

The following are the supported integration points. A control must not retain
the profile and access unrelated services through it. A narrow type is a
compile-time boundary for code review, not a security sandbox.

| Owner | What it may access | Lifetime and release |
| --- | --- | --- |
| MainWindow construction | Compose the profile, window, callback bindings and settings registration. Only the interactive constructor starts Filo. | Keep IAsyncDisposable for the profile and DesktopRemoteServices for listener shutdown. Preserve the injected notification adapter for tests. |
| SettingsPanels | Register pages by destination with the exact settings types. Retain only editors whose unsaved state or asynchronous operations outlive a page. | Flush page edits before changing destination, guard draft, voice, MCP and shell in order, close Remote on departure, and detach instructions. Keep the previous MCP editor on return. |
| DataSettings | Use IArchiveTransfer, IBackupSettings, the footprint reader and the current storage picker. | One ArchiveActivity for navigation checks, preview cancellation and shutdown. Resolve the picker only on first access. |
| WindowPreferences | Read layout and display groups atomically per read. Persist only the drawer pin. Supply each notification switch separately. | Re-read the live settings on demand. Preserve legacy missing and malformed flag defaults. |
| ConversationPrompts and LoopBackdrop | Observe the original question, confirmation, loop and failure producers. | Detach prompts when runtime observers retire. Remove loop listeners and stop the timer on window close. Keep the original dispatcher and late-result checks. |
| IConversationDrawer and IChatSessionTools | Use current selection, expected row and pin state through existing mailbox commands. Tool panels consume the same commands as the composer menu. | Bind once at construction. Re-read the selected chat before acting on menus. Drawer title requests keep their existing cancellation source. |
| ChatPresentation and ComposerQueueWatch | Bind graph and reply events, selected read acknowledgement and a watch on the selected mailbox. | Disconnect the outgoing watch before retiring the presentation. A disposed presentation rejects new subscriptions. Dispose unsubscribes from the original producers and revokes the read token. |
| ChatComposer and ComposerSession | IComposerEditors creates a mount and reports draft invalidations and save failures. The mount invokes the shared writer and imports. | Detach the previous mount and invalidate delayed publications. Dispose unsubscribes draft and save listeners. A pending transfer uses the original epoch. |
| PeerWindowSession | Current policy, creation-order catalog, peer factory and publication callback. | Keep one restoration and drain accepted actions before disposal. Prevent an old restore from taking over after closure. |

The window no longer has a field typed DesktopRuntime. Startup and the settings
registration helper still take the concrete profile, including callbacks that
must resolve current settings or a newly injected remote manager when invoked.
Those callbacks may retain the profile through their closure. They do not pass
it to the individual page. Comparing direct instance access on the two window
receiver names against 3a4dbae gives 63 to 43 distinct member names, all remaining
access in MainWindow.axaml.cs. This count includes construction-time bindings
and excludes static functions. It measures direct coupling, not total behavior.

### Retained concrete dependencies

- DesktopRuntime constructs the store once and owns its disposal. RuntimeHost
  retains that store for mailbox creation and recovery. ConversationRuntime
  binds admission, guidance and execution at construction, then retains a graph
  reader for its own calls. RunAdmission compares the durable identity on uncertain
  commit. GuidanceQueue keeps media reservation and consumption together.
  RunExecution coordinates checkpoints, tool transitions, stopping, finalization
  and recovery. Splitting these operations into new stores would risk divergent
  identity, ordering and publication. Separate one-consumer mirrors of every
  transaction add no independently verified behavior in this change.
- BranchCommands, ConversationTreeDeletion, SubagentToolSet and archive import
  still coordinate graph mutation, ownership and dependent media or metadata.
  Keep their conditional store operations intact. PeerSyncService needs the
  same store for grant changes, catalog refresh and sync publication. Its
  PeerGrantCatalog and AnswerTransfers now receive read-only capabilities.
  LibraryNative still coordinates the prompt block list, settings and file
  stores under the existing library protocol. See [remote consumers](remote-consumers.md)
  for listener, browser and Filo ownership.
- ChatPresentation, ComposerQueueWatch, ComposerSession and OpenAiChatGeneration
  retain their public constructors. They bind narrower fields at entry. A caller
  need not migrate existing construction sites. Generation projection, settings,
  draft writes, search and history use the original transactions. Introducing
  another implementation requires the same expected-value checks, cancellation
  points and publication order.

### Deliberate differences and review checklist

The native attachment path now rejects stale editor epochs on drop and never
opens a source from a detached editor. Pending uploads conditionally append
against the captured epoch. Deleting and then recreating a chat with the same
ID cannot transfer old bytes to the new draft. A normal new-chat handoff has
its existing semantics and does not itself rotate a deleted-owner epoch.
Queue reads with no changed items still return no visible delta. An unexpected
exception escaping the shutdown drain now faults its already-published task
instead of leaving all concurrent exit callers waiting. Normal cleanup still
collects failures in the same order. The title service is allocated during
composition and reads its preferences at request time. No generation, account,
sync grant, backup format or provider selection defaults change.

For a new setting, define its product behavior and storage contract first.
Register its page in the matching SettingsPanels binding with narrow input types.
Use an explicit guard and a matching close path for an editor. Add tests for
returning to the owner and rejecting stale callbacks. For a new store consumer,
start with the smallest existing reader. A single operation can receive a
method group. Add a new capability only for a coherent independently testable
boundary. Never bypass expected-revision or permission checks to fit an interface.

## Verification

Compare syntax-tree receiver sets against the frozen census and inspect retained
objects and bindings by hand. Run isolated runtime tests for draft freeze,
stale completion, queue replacement, presentation disposal, sync, graph and
archive behavior. Run real-window fixtures using temporary profiles for settings,
voice, language, task navigation, model selection and sync closing. Compare
public signatures and list deliberately added capabilities separately. Keep
Windows deployment, pairing and external providers out of synthetic verification.


ConsumerBoundaryTests covers reentrant and concurrent shutdown, failure order,
owned and borrowed clients, live settings and drawer pin isolation, queue
retirement, detached editor input and a real SQLite delete and recreate during
file enumeration. Run it with the runtime test project and an isolated artifacts
directory. The real-window groups include voice-drawer, peer-list, thinking-switch,
task-pickers, languages, model-context, settings-workflows, branch-admission and
notifications. The root verification record tracks the final integrated run.

## Compatibility and assembly visibility

Treat the public APIs on DesktopRuntime and SqliteConversationStore as
compatibility surfaces for existing callers. In particular keep legacy
constructors on ChatPresentation, ComposerSession and ComposerQueueWatch and
the Filo start methods. Public visibility also permits calls from another
project in the solution. It does not define a public wire format or a plugin
API. Do not grant a friend assembly general access just to hide a single role.

| Role | Binding and reason for access |
| --- | --- |
| IComposerEditors, IChatSessionTools, IConversationDrawer, IConversationContextActions, ILoopSignals | The Avalonia project binds these to editors, menus, drawer, context actions and loop display at startup. They do not own process lifetime. |
| IChatPresentationSource and IChatSignals | Execution-only subscriptions and graph reads. The presentation and mailbox each detach their own callbacks. |
| IConversationSnapshots, IConversationHeaders, IConversationMessages, IConversationHistory | Choose the projection a consumer reads. Use IConversationGraph or IConversationContent only where both inherited reads are required together. |
| IConversationSyncState, IChatPresentationStore, IAutomationCatalogStore | Distinct sync policy, visible graph and task catalog queries. Avoid exposing these combined surfaces to pure row rendering. |
| IConversationSettings, ICompactStore | Settings patches and compression removal must keep expected-value checks inside the writer. |
| ISharedChatCatalog and IAnswerMedia | Grant and attachment lookups in Execution. Neither reader grants sync permission. |
| IDraftReader, IDraftTextStore, IDraftMediaStore, IComposerStore, IRemoteDraftSources | Text batch, prepared media, full draft transition and temporary source retention have distinct write authorities. |
| WindowPreferences | The Avalonia shell reads layout, message presentation and alert choices and can update drawer pinning. |

These roles are application contracts across projects. The compatibility
surface retains 246 and 111 public declarations respectively. A reference
through a role can still retain the underlying instance. Avoid casting back,
storing a page callback past disposal or re-exporting a role collection.
A new implementation is justified when it owns state or a transaction, not
simply to forward calls from another service.
