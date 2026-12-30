# Desktop runtime composition

## Contract

`DesktopRuntime` remains the application entry point for existing callers.
Its constructor owns the lifetime of the HTTP client, settings store, durable
store and runtime host. Prefer the smallest applicable feature interface in
UI code. Keep new feature logic in a single owner. Do not add another runtime
part, an extension that mutates the runtime or a helper that captures the
whole application. A compatibility method should carry arguments to the
feature and return the original result, including exceptions and cancellation.

## Ownership and invariants

- Display projection resolves references only within the same run and chat.
  Sharing reads one graph, the selected path and finalized messages only.
  Neither operation may alter stored messages, expose protocol rows or
  reconstruct content from a different branch.
- History tools take the durable store and live lookups for catalog, progress,
  permissions and preferences. Check permission before doing work and again
  before publishing results. User-initiated drawer search stays independent.
- System prompt editing owns draft normalization, revision validation and the
  atomic settings update. Chat-specific selection stays with the conversation.
- Generation preferences validate global defaults, context and thinking
  options. Per-chat generation overrides live in a separate workspace. The
  editor captures the current revision and commits only inside the conversation
  idle gate. A draft that has become a conversation must reject a stale edit.
  Remote and local attachment preparation share one payload builder, which
  checks live shell permission for every local-file reference.
- MCP presentation can inspect partial JSON only to label a tool. Discovery
  checks enabled state at invocation and across a reconnect, while execution
  always requires a unique descriptor from the current server snapshot.
- Provider catalog JSON serialization must round-trip unknown fields, stable
  order, cache preferences and legacy custom providers. Credential publication
  and revision checks stay with the existing provider edit transaction.
- Title generation serializes request replacement per chat. Automatic requests
  cannot replace a pending request. A manual request cancels its predecessor.
  Preserve the timeout and final comparison against the original chat title.
  A model completes the title only after an accepted non-tool response.
- The Filo composer publishes an explicit allowlist of resolved settings. It
  validates a complete patch against the selected model, live tools and prompt
  availability before handing it to the conversation owner. Local and remote
  controls share the policy for linked and independently disabled groups.
- Release checks share a single in-flight gate per runtime for both startup
  and manual checks. Preserve cancellation and the recorded daily attempt.
  Feedback uses the same settings and network client as the application.
  Keep receipt claiming atomic and leave consent and UI state to the caller.
- Keep the host, archive and automation locks in the original order. Read
  settings and credentials at the existing boundary. Moving a callback must
  never turn a live permission check into a captured permission value.
- Manual and scheduled exports share one archive admission gate. Import
  reserves the host, then the archive gate, then the automation gate and
  rejects running tasks. A failed import rolls back only settings still
  equal to the staged values, preserving concurrent edits.
- A voice admission owns its optional frame path after the file closes.
  Failed preparation releases the staging file. A queued turn transfers
  cleanup responsibility to the conversation, as does direct acceptance.
- The automation scheduler owns the periodic timer, cancellation and the
  in-flight task table. Admission and archive import use the same gate. Reserve
  each key before launching, release it on failure or settlement and preserve
  the two-run limit. Stop the pump before draining host work, then await all
  reservations and flush pending failure records. The chat catalog excludes
  current and legacy automation sessions for both local and remote callers.
- Tree deletion reserves the parent first, then each child. It waits for
  active runs before committing deletion and releases every reservation on
  failure. Only a committed deletion may forget drafts and retire sessions.
  The single-child path uses the same retirement logic.
- Plan tools check group permission in the conversation mailbox and require
  the current executing batch for writes. Subagent result projection only
  returns settled, undelivered receipts. A successful admission owns receipt
  consumption, so listing and rendering cannot mark a result as delivered.

## Acceptance

Exercise signed and interrupted tool history, sharing, disabled history,
prompt drafts and concurrent edits, submission receipts, cancellation,
overlapping release checks, generation overrides, Compact, attachment handling
and MCP discovery after permission changes. Cover scheduled and manual launches,
failure reporting, shutdown, branch deletion and live subagent reservations.
Run the complete runtime tests and compare the
aggregate class, field and partial declaration inventory. Update this file,
the architecture index and relevant contracts whenever ownership changes.
