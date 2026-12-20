# Root conversation, subagents and Plan history

**Design review · 2026-12-20 · Android, Desktop and their WebUI hosts**

This amendment to [CRDT sync](crdt-sync.md) defines the next two-device
profile. The [v3 implementation](sync-text-prototype.md) remains the shipping
contract until both clients qualify a new profile. "v4" below is a proposed
version. Existing credentials, logs, runtime ownership and tool permissions
remain outside shared history. No change to the one-phone, one-computer limit.

## Product requirements

1. One grant covers the root and every owned subagent conversation, including
   agents created later, inactive agents, all branches, settled runs, native
   agent traces and eligible media. Preserve the existing full-fidelity rule.
   A root must never claim completion based on its own messages alone.
2. Only the main conversation can change synchronization. Every descendant
   inherits **all** sync properties, including audience, share, pause, resume,
   stop, removal, reopen, retention and recovery scope. No child grant, override,
   pin-to-device, independent sync settings, alternate sharing mode or action
   that changes a child's sync scope. Show parent-owned, read-only status when
   needed. A child may report a specific pending asset or error. No control in
   a child menu, settings search, link, WebUI or API may bypass this rule.
3. Synchronize each conversation's own ordered Todo list and Goal separately.
   Do not combine the parent and child Plans. Treat these as durable state even
   when a local device disables the tools. The toggle for including the Plan
   after Compact controls model input only.
4. Every new manual Compact, automatic Compact and Recompact captures **both**
   Plan fields at admission, even when inclusion, an individual feature or
   the Plan tool group is disabled. Persist the immutable snapshot alongside
   the successful summary. Include it and saved post-Compact user-input deltas
   in shared history. Never synthesize old snapshots from current state.

## Shipping gaps and owners

| Area | Current evidence | Change required |
|---|---|---|
| Membership | Android RoomSyncStore.snapshot and Desktop SqliteConversationSync validate a user root without a parent or task | Keep root checks. Add a distinct, validated descendant path. |
| Local removal | Android PeerGraph and Desktop RequireIdleSync guard linked children | Check the entire tree at one verified frontier. Retain the guard until the new protocol qualifies. |
| History | v3 inventories describe one graph. The two stores use local run, message and child IDs. | Bind portable IDs and ownership edges before applying references. |
| Plan | Android CompactPlan.kt gates capture with includesPlan. Desktop ConfigurePlan and DesktopRuntime.Compact gate capture with enabled projection. | Capture unconditionally. Filter only in the request projectors. |
| Recovery | Android PeerGraph local-copy logic clears sourceJson and planSnapshotJson. Desktop recovery strips relationship fields. | Classify portable provenance separately from executable receipts and remap the complete tree. |
| Delegation | Current execution forbids nested delegation on Desktop | Preserve execution restrictions. Handle validated historical descendants recursively without enabling new nesting. |

## Scope, authority and identity

- Resolve a root **inside each write transaction**. Recheck pair, membership,
  root incarnation, grant epoch, requested action, ownership and caller. Reject
  a child-targeted scope mutation even if the payload names a valid parent.
  Never silently redirect a child request into a whole-tree destructive action.
- Follow explicit ownership only. References in tool output, Markdown, pasted
  identifiers, forks, task history, ordinary links and Remote sessions do not
  grant access. A task that happens to reference a root stays local. Include
  children of nonselected branches. Never infer parenthood from a title.
- Bind each member to a portable conversation ID scoped to this root incarnation.
  Persist parent ID, creation event and optional originating run/message IDs,
  portable display metadata and terminal result provenance. Keep local IDs out
  of reference fields on the wire. Preserve literal original arguments and
  results as recorded. Resolve structured references through an ID map without
  rewriting opaque text. Same-name agents and simultaneous spawns stay distinct.
- Exactly one root and at most one immutable parent per child. Missing parents
  or dependencies wait in bounded staging. Reject cycles, reparenting, duplicate
  IDs with different content, foreign references and invalid origin types.
  Use bounded iterative traversal. An invalid member cannot appear as a normal
  chat, obtain its own grant, or prevent another root from progressing.
- Native child history stays accessible under its parent with the normal back
  navigation. Rebuild the child list, detail links and result associations.
  Keep children out of the normal drawer, independent sync controls and regular
  chat counts. A search hit must respect ownership and navigate through the
  parent. Revalidate on back, deletion, branch changes and stale links.
- Inbound history has no execution authority. No replayed tool, child spawn,
  task, queue claim, notification, completion callback, pending approval, resume
  or parent wake. Keep running jobs, credentials, permission grants, raw request
  headers, diagnostic logs, unsent drafts and execution queues on the owner.
  Imported completion records are historical only. Scope receipt identities
  by parent, child and terminal result. Interleaved results cannot acknowledge
  one another. A fresh explicit local run still needs ordinary admission.

## State and merge algorithm

Reuse the existing authenticated inventory and durable fact set. Specify a
versioned envelope with these logical records before freezing bytes.

| Record | Required contents |
|---|---|
| Root manifest | Version, root incarnation, existing pair/grant binding, member heads, removal heads and covered inventory |
| Member | Stable ID, immutable ownership edge, revision heads, terminal run references and media references |
| Plan write | Member, field, unique durable event ID, observed predecessor IDs, normalized ordered list or complete Goal value, explicit clear |
| Compact attachment | Member, immutable summary generation, covered branch and input identities, snapshot version, Todo and Goal values with observed heads |
| Input delta | Exact real user message generation, source Compact, affected fields, clear markers and covered heads |
| Removal | Existing lifecycle identity, scope, affected subtree and observed facts. Keep suppression evidence after payload reclamation. |

Use canonical field encoding on both devices, explicit presence bits and the
existing authenticated record framing. A changed payload under an immutable ID
is invalid. Reuse v3 identities unchanged. Bind a new snapshot side record to
the exact generation and source path, leaving existing sealed message bytes
untouched. Do not infer equality of generations from text, timestamps or labels.

- Each local mutation commits the native row, portable mapping and pending
  change atomically. Include edits from tools, settings, WebUI, clear actions,
  child creation and settlement. A Plan-only write must invalidate the root
  inventory even when message count, title and last activity are unchanged.
- Todo and Goal are independent causal multi-value registers per member.
  Compare by observed predecessor coverage, never by device clock. Discard
  dominated heads, ignore repeats and retain concurrent alternatives. Combine
  independent field edits. Equivalent concurrent values may share the display
  value while preserving all heads. Merge dependencies in any delivery order.
- The current Todo API replaces the entire list. Preserve order, duplicates,
  content and status. Concurrent edits, reorder versus clear, and equal labels
  with different status keep both versions. No index or text matching. Treat
  objective and Goal status as a single value. No automatic preference for
  completed work. Do not silently merge disputed versions into a provider input.
- Proposal: allow history viewing and unrelated operations during conflicts.
  Resolve only disputed fields before a new operation reads or replaces them,
  including Compact if it would project disputed content. When the feature
  is disabled, freeze all unresolved alternatives as metadata without choosing
  one. A later resolution is a new fact, never a retroactive summary edit.
  A resolution observes all competing heads. A concurrent
  remote edit can reopen it. A running request keeps its admitted view. Its
  eventual write uses the heads it actually observed. Do not block other
  roots or drop receipts for already validated alternatives.

## Compact, request projection and cache continuity

1. Read the selected path, admitted Plan and causal frontier from a consistent
   revision before summarization disables normal tools. Freeze this input for
   one attempt. A later tool update or remote merge cannot change its snapshot.
   Recheck admission and source path on commit. Drop failed, cancelled or stale
   attempts without replacing the last successful boundary.
2. A **known empty** snapshot contains Todo `[]` and an explicit Goal clear.
   A legacy absent snapshot means **unknown**. A missing field on an input
   delta means **unchanged**. Never conflate these cases. For a partially known
   legacy record preserve known fields and unknowns. Do not silently materialize
   missing state from current data, including during migration or restore.
3. Link the immutable snapshot to the actual Compact generation even if
   Recompact reuses a local row ID. Retain older boundaries for other branches.
   A competing Compact on a different path has no effect on this path. Never
   combine overlapping summaries or revive discarded boundaries.
4. For each request select its nearest valid successful Compact. Render only
   its frozen snapshot and subsequent saved deltas on this branch, filtered by
   the admitted include switch and allowed Plan fields. The snapshot is
   private metadata, excluded from display text, exported public shares and
   the summary prompt unless independently authorized by normal projection.
   Disabled on one device must never strip the stored data received by another.
5. At the next real user input compare the current admitted Plan against the
   branch's last known snapshot, saved deltas and successful Plan replacement
   results. Record changes once, including clears, independent of whether the
   request currently renders the fields. No synthetic turns, retroactive edits,
   preview writes or duplicate deltas on retry. A receipt or automatic child
   result is not a real user input. Old branches with no provable baseline
   stay historical. If needed, record a new explicit baseline at the next real input.
6. Persist canonical data, not a localized wrapper. Use one projection for
   token estimation and actual requests. Unrelated Plan changes never rewrite
   a historic prefix. With the same path, settings, provider format and model,
   identical inputs should reconstruct identical bytes. A toggle that changes
   rendered input may still cause a provider cache miss. Do not inject hidden
   content to force a cache hit. The include switch stays a local preference.

## Transfer, restart and concurrency

- Enumerate the authorized tree at a consistent revision. Advertise changed
  immutable records and their dependencies with paged, bounded manifests.
  A new descendant re-dirties its ancestors. Send only missing records, with
  independent attachment repair and digest deduplication within authorized
  scope. A digest is never sufficient permission to read a local file.
- Keep the last consistent tree visible during partial delivery. Stage each
  bounded batch durably and apply dependency-closed member changes in one
  transaction with their mappings, parent links, Plan heads and frontier.
  Never publish a dangling member or result. A prior revision may be displayed
  while newer facts wait. Receipts acknowledge only verified committed facts.
  Retain pending work across crashes before commit, after commit and before ACK.
- Live runs stay on their owner. Sync settled independent history incrementally.
  An active child, unresolved attachment or missing dependency keeps the root
  pending with its specific reason. A partial grant, rejected change, legacy
  peer or interrupted transfer must not be labeled fully synced. Re-evaluate
  on child settlement, a new edit, reconnect and restart. Distinguish fully
  delivered concurrent alternatives from a conflict needing user resolution.
- Keep existing per-record and media caps. Enforce aggregate per-root, member
  count, traversal depth, staging and concurrent transfer budgets before
  allocating. Freeze numeric limits against both stores before implementation.
  On overflow retain source data, explain the limit and continue other roots.
  No silent truncation, partial success receipt or uncontrolled retry loop.
- Check pair and grant epochs again before publishing staged data and after a
  pause or revoke. Old transfers cannot cross a stop, restore, unpair or new
  root identity. Rebuild indexes from durable facts after process death.

## Lifecycle and ownership races

| Action or race | Required behavior |
|---|---|
| Pause, resume, Stop Syncing | Freeze transport for the whole tree on pause. Keep local changes and reconcile on resume. Stop retires the grant, retains both local trees and fences old transfers. Re-share requires a new grant and reconciliation of surviving identities. |
| Local copy or independent Fork | Allocate a fresh root and map copied member, branch, summary and result references atomically. Copy only owned history in scope. A reference crossing that boundary stays historical and cannot import a foreign tree. Preserve attachment leases. No inherited grant or executable work. |
| Remove from This Device, then reopen | Require a live, durable peer retention reservation on the exact complete frontier including descendants, Plans, media and pending changes. Serialize competing requests per pair and root. The retaining peer cannot evict until a complete copy is verified back or the user explicitly deletes the tree. Refuse offline eviction, stale ACKs and ambiguous outcomes. Persist the exclusion until explicit reopen. |
| Move to Trash or Empty Trash | Confirm at root scope including descendants. Revalidate the confirmed identities and revisions. New or changed entries need new confirmation. Keep original dual-clock retention and hidden permanent removal records. Refuse partial destructive changes. |
| Late edits, spawns, results or files below a deleted root or branch | Suppress the affected subtree. Keep unseen concurrent work under Recovered Changes with its ownership path. Never expose a child as a root or let late data undo deletion. A branch removal affects only ownership originating exclusively inside that branch. |
| Restore as New Chat | Restore the recoverable tree under fresh identities, remap structured references and leave the old deletion in force. Never use current Plan values in place of missing snapshots. |
| Forget device, key loss or repair | Forget clears only local Trash for that pairing. Keep ordinary and recovered histories. Key loss isolates local data for recovery. No implicit purge, re-grant or authorization of a new peer. |
| Child deletion requested by an agent | Never interpret this as Stop Syncing. Pending review, reject on shared trees. If allowed, require the authorized parent, existing delete permissions and an idle subtree. Record a replicated removal for the exact child incarnation. Preserve the parent's emitted trace and quarantine unseen concurrent work. |

Before destructive operations, check every member for live or queued work,
unsent drafts, undelivered completions, missing data, pending edits and
unresolved dependencies. Defer local disposal while work is protected. A
remote removal fences new work, preserves unseen work for recovery and does
not execute or silently cancel a local operation. Never release the last
attachment reference while any retained history still depends on it.

## Upgrade and rollback proposal

1. Keep the existing pairing. Negotiate the new profile and its required
   capabilities before any history write. An incompatible peer must upgrade.
   Keep local operation available. Never fall back to a lossy v3 upload.
2. Preserve existing identities, accepted legacy commitments, removals and
   suppression markers. Backfill membership and Plan heads lazily per root
   with a durable migration cursor. No whole-database startup scan. Two
   independently changed legacy Plans start as concurrent versions, unless a
   common ancestry is provable. Equal values converge without duplicate rows.
3. Proposed consent for already shared roots is one review per sending device
   and pairing before exporting newly covered data. Show affected roots,
   descendant counts, Plan history and media scope. Declining leaves these
   roots pending or allows stopping the root. A new grant explicitly covers
   current and future descendants, even when Plan injection is off. Never
   silently enable publishing for failed, stopped, excluded or trashed grants.
4. Preserve known legacy snapshot fields as written. Missing data stays
   unknown. Conflicting evidence for the same immutable boundary requires
   inspection. Do not duplicate the summary or its conversation to resolve it.
   Reject incompatible older writers after migration. Rollback disables new
   exchanges and retains the new data for an upgraded reader.
5. Apply v3 aggregate limits across the **whole tree** at first, including
   4,096 settled runs, 8,192 messages, 12 MiB text and detail including Plan
   records, 1,024 unique files, 128 MiB per file and 512 MiB total media.
   Proposed initial bounds are 256 members including the root and 16 parent
   edges in a path, subject to both clients' resource tests. These bounds
   never authorize deeper execution. Keep the stricter platform row limits.

## Worked path

Android compacts with inclusion off at Todo A and Goal G. The PC receives
that boundary, independently changes the Goal to H, and the phone clears
Todo. Both converge on an empty list and H. Re-enabling inclusion reconstructs
the original A and G at the summary and the changed fields on their actual
subsequent inputs. Changes without a recorded input or tool result become a
delta at the next real user input. No existing message is edited. A child
created while offline brings its own Plan and snapshots under the same grant.
Receiving the child's terminal result must not wake the parent a second time.

## Implementation sequence and acceptance gates

1. Resolve scope expansion, agent deletion and last-copy protection. Freeze
   version negotiation, field encodings, limits, fixture vectors and error
   codes for both implementations before enabling a writer.
2. Separate capture and projection locally in Room and SQLite. Update request
   estimation, history inspection, local copy and recovery. Validate this
   independently of pairing. Migrate without changing legacy message bytes.
3. Add transactional Plan events, tree mappings and authorization checks to
   both stores. Verify pure merge order independence and deterministic
   projection against shared fixtures. Gate every native and WebUI mutation.
4. Add bounded inventory, dependency staging, attachment repair, lifecycle
   barriers and restart recovery. Surface root status and specific failures,
   read-only inherited child status and disputed fields using native controls.
5. Run both native suites and real interop in isolated profiles in both
   directions. Verify migration and downgrade refusal before enabling the
   new profile. No partial release that advertises full coverage.

| Fixture family | Required assertions |
|---|---|
| Capture and rendering | Manual, automatic, Recompact, failed, cancelled and stale attempts. Cross inclusion on/off before and after, Todo only, Goal only, neither, tool group disabled, empty, explicit clear and legacy partial. Assert persisted data, request bytes, preview cost and no extra writes on retries. |
| Causal merge | Offline independent fields, duplicate labels, concurrent replacement versus clear, same-value writes, resolution racing a third edit, reverse delivery, replay and restart. Compare heads and values on both devices. |
| Branches | Concurrent Compact and reply, regeneration, branch switch, undo boundary, successive summaries and intentional re-use of a local row. Check exact input links and no double injection. |
| Membership | Existing and later children, simultaneous same-name spawns, nested history, nonselected branch, result before parent, orphan, cycle, duplicate ID, cross-root link, task, stale deep link and direct child API attempts. Verify no extra drawer row, grant or execution. |
| Transfer | Child-only update, Plan-only update, missing blob, shared digest, exact cap and cap plus one, interrupted batches, lost ACK and process death on both sides of commit. Verify bounded retry and unrelated-root progress. |
| Lifecycle | Two simultaneous evictions, stale confirmation after a spawn, offline deletion versus edit, pause during upload, re-share, restore, empty, unlink, key loss, expired clock, independent copy and late replay after purge. Verify original traces, leases, local recovery and no resurrection. |
| Compatibility | Paired v3 to mixed versions to both upgraded, interrupted migration, review declined, divergent old Plans and previously absent snapshots. No unauthorized export, duplicate branch or downgrade write. |

## Decisions for review

- Existing shares can receive newly covered history automatically or require
  the one-time review above. The latter makes the expanded audience explicit.
- A parent tool deleting a shared child could remove history on both devices.
  Recommend blocking that operation on shared trees until explicitly allowed.
- Recommend online last-copy protection above. It trades offline eviction for
  a durable surviving copy. Pause and Stop Syncing remain available offline.
