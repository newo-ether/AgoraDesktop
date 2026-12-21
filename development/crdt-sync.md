# CRDT conversation sync and Dispatch

**Product design · First edition · 2026-12-17 · Android and desktop**

A person can start a conversation on one device, continue it on another and
keep both branches if the devices worked offline. They can also ask a specific
device to run a request. Copying history must never start that request.

This document defines intended behavior for the first release. It makes no
claim about features available in current builds. Sections 1–7 set the product
baseline. Section 8 gives acceptance scenarios. Section 9 lists decisions
that still require agreement. A pending decision cannot grant access to data
or authorize execution.

## 1. What belongs together

The unit of conversation sync is **one root conversation**. It includes every branch,
candidate, linked subagent conversation and eligible attachment reference.
A device may download these incrementally. A branch, a generated answer and
a subagent cannot independently expand the audience of their root.

The [conversation family amendment](sync-conversation-family.md) specifies
root-only synchronization controls, inherited descendant scope, causal Todo
and Goal state, and unconditional Compact snapshots. Version 4 automatically extends
existing active root grants after both devices upgrade. Local removal
requires no remote confirmation and can discard unsynced work.

The Drawer has one conversation list. A conversation appears once, under its
usual pin and ordering rules. **All**, **Synced** and **Local only** filter
that list and its search results. The Synced filter includes shared conversations
that are offline, paused, pending or in error. Filtering never changes sharing,
the default for New Chat or the execution device.

Keep four questions independent throughout the product.

| Question | Owner | Example |
| --- | --- | --- |
| What should the next ordinary chat use? | This device's creation preference | Local only |
| Who may receive this history? | The root's scope and authorized membership | Phone and work PC |
| What has arrived? | Each device's delivery and application state | Saved here, waiting for the PC |
| Who runs this request? | The admitted request on its chosen device | Work PC |

A shared conversation has a stable identity and an access scope. A local-only
conversation has no entry in the shared directory. A sync icon, device presence
or a successful transfer cannot determine membership or execution authority.

## 2. First use and New Chat

### Personal identity and enrollment

The first release connects devices belonging to one person. Generate a local
key-based identity without a hosted account, offer one recovery key and use QR
pairing to authorize a new installation. Give each installation its own identity
so that one device can be revoked separately. Keep identity and device distinct
for future collaboration. Multi-user sharing is outside this release.

**Manage devices** is a per-device privilege. Start with the first device as
an administrator. New devices are ordinary members unless the user explicitly
enables that privilege. Any administrator can pair or remove devices and
change roles after local confirmation. Keep at least one administrator.
No recovery key is required for these everyday actions. Losing one phone
should usually mean revoking it on another administrator and pairing a replacement.

An administrator receives no extra conversation access, backup decryption
key or Dispatch permissions by virtue of this role. Members can continue to
sync authorized chats while all administrators are offline. If administrators
make incompatible changes offline, pause sensitive operations and present
one device list for review. Never automatically combine grants.

For an ordinary **shared** root, preselect all currently trusted devices.
The owner can exclude individual devices per conversation. Show that audience
before sharing. Explicit exclusions survive reconnects, relay changes and bulk
enrollment. Trust alone never turns a local conversation into a shared one.

During pairing, offer **All eligible history**, **Selected conversations** or
**Future conversations only**. Require a deliberate choice before granting
historical access. Only eligible shared roots can be included. An explicit
restriction, including a Dispatch restricted to two devices, takes precedence.
Future-only enrollment excludes later replies to old roots too. A late upload
of a root created offline before enrollment must preserve its original audience.
Do not infer enrollment from arrival time or a device's clock.

### Defaults

| Control or action | Initial behavior | Effect of a later change |
| --- | --- | --- |
| **Enable sync** | Off on a fresh installation. No implicit enrollment or upload. | Controls transfers on this device only. Turning it off pauses existing memberships. |
| **Sync new conversations** | Off until enabled here. Available once sync is configured. | Changes the default for future ordinary chats on this device only. |
| **Conversation sync** on New Chat | Inherits the effective device default. | Overrides this draft only. The next fresh New Chat reads the device default again. |
| Existing history after pairing, upgrade or enabling either switch | Local chats stay local. | Sharing existing history requires explicit selection. |
| **Run on** | This device. | An explicit Dispatch targets one named installation for this request. |

Both switches are device preferences. An archive, paired device or restored
account cannot turn them on. Setup may offer the second switch during enrollment.
The New Chat menu shows the chosen audience before the first upload.
Until the user authorizes an audience, the app must keep all conversation
data local, including titles and thumbnails.

### When the choice takes effect

1. Opening New Chat creates a local workspace. Show the effective scope in the menu.
   Keep device information out of the title bar and welcome message. Empty
   workspaces, draft text and staged attachments stay on this device.
2. With no explicit override, reflect changes to the device default while the
   workspace is still empty. Once the user starts composing or chooses a scope,
   keep the displayed choice with that draft. Returning to it must not silently
   broaden its audience.
3. At the first accepted send, commit the root identity, chosen scope and first
   durable input together. A shared creation also records its pending sync work
   in that transaction. A cancelled or rejected send creates no shared entry.
   A generation failure after admission belongs to the committed conversation.
4. Revalidate the displayed scope at admission. If it lost authorization or the
   audience changed, ask the user to review it or continue locally. Do not silently
   publish to a replacement audience.
5. A network outage alone preserves a valid shared choice. The device saves
   changes locally and catches up later. Explicitly turning off Enable sync
   pauses transfers and gives fresh chats a local-only default. Remember the
   second switch for when sync resumes. A pending shared draft needs an explicit
   choice to resume sync or send locally.

**Example.** A phone creates A with automatic sharing on, turns it off and
creates B. A still exchanges edits. B stays local even if the phone turns the
switch back on. The PC's own New Chat preference never changes.

### Other creation paths

| Origin | Scope at creation or continuation |
| --- | --- |
| Continue, Edit, Regenerate, rewind or switch candidate | Preserve the existing root and scope. Browsing never reassigns a chat. |
| Fork | New root with independent history. Default to the source audience or a narrower one. A local source stays local even when automatic sharing is on. |
| Subagent | Inherit the parent scope. Preserve ownership links without transferring the worker or its permissions. |
| Loop | Use the existing root. Scheduling and execution stay on the owning device. |
| Scheduled Task creating a chat | Local only by default. Ordinary New Chat settings do not authorize unattended sharing. |
| Import or ordinary backup restore | Local only by default. Preserve provenance for reconciliation. Do not reactivate old membership, commands or schedules. |
| WebUI connected to a host | Use the host's scope rules and displayed default. A browser session is not an independently paired replica. |
| Dispatch creating a new chat | Explicitly disclose the requester and target as recipients. Require both to be authorized. Do not include a third device implicitly. |

## 3. Managing an existing conversation

Use the Drawer context menu on desktop and the corresponding long-press menu
on Android. Keep the unread marker reserved for unread generation results.

| Action | Local result | Effect elsewhere |
| --- | --- | --- |
| **Enable sync** on a local chat | Show the audience and included history. The explicit switch or menu action authorizes queuing without another dialog. The two-device prototype includes settled branches, tools and eligible attachments. Linked agent chats remain separate. | Only authorized recipients can discover the shared root. |
| **Manage sync** | Show scope, known delivery state, pending media, errors and available actions. | Opening the sheet changes nothing. |
| **Pause sync** on this device | Keep history, local changes and membership. Mark pending edits. | Other devices continue. No deletion or revocation is sent. |
| **Save a local copy** | Create an independent local root with new identities and its own media references. Leave the shared original intact. | No change to the original. Future edits to the copy stay local. |
| **Remove from this device** | Evict this copy and remember the exclusion across restart. Offer to reopen it explicitly. | Keep the shared history and membership. This is not a security revocation. |
| **Revoke device access** | Record an authorized membership change. | Prevent future access after the change takes effect. Previously received plaintext cannot be recalled. |
| **Move to Trash** | Default shared deletion. Show the affected devices, confirm and move the root out of the Drawer. | Replicate the deletion to all members. Show pending delivery while offline. |

### Shared Trash

Keep a deleted shared conversation in Trash for **30 days**. Allow early
permanent deletion with separate confirmation. A device that learns of the
deletion late must honor the original deadline. Restore creates a new identity
within the authorized audience. No stale replica can reopen the old identity.

In the two-device protocol, the authenticated permanent-deletion marker is
authoritative, including when it arrives after a long offline interval. A
timestamp alone cannot distinguish an old deletion from a slow peer clock.
Both automatic cleanup and the restore cutoff therefore require the original
deadline and 30 days of local monotonic elapsed time since observing deletion.
Persist that elapsed time locally across restarts. On reboot count only
verifiable uptime, and start from zero for legacy records without a checkpoint.
This can delay cleanup on a late replica until the sender confirms expiry.
Show the clock warning in place of an unreliable date. Replaying or merging
a deletion never resets the checkpoint or advances elapsed time.

Keep concurrent offline additions in a separate recovery record. Let the user
inspect and save them as a new conversation. They never undo deletion or
automatically republish the old transcript. After permanent deletion, block
old content from re-entering shared storage. Preserve previously unseen local
work for local review without retrieving purged history. Retain enough deletion
metadata to reject stale changes even after content leaves Trash.

A local-only chat keeps the existing local Delete action. For shared chats,
show the scope in the destructive action itself. Do not attach remote deletion
to a generic toggle, local cache cleanup or removal of the last visible branch.

Before eviction, account for unsent changes, active runs and undelivered requests.
Finish or safely preserve them first. If making a full local copy requires missing
content, fetch it or surface the missing items before claiming success. An
independent copy must not depend on continued access to the original.

**Sync and backup are independent.** Sync propagates changes including deletions.
It never enables automatic export or selects a backup folder. Existing desktop
backup defaults remain unchanged.

### One recovery key

Ask the user to save one recovery key at setup. Never ask for a second backup
password or for the recovery key during ordinary sync, pairing or revocation.
Explain that anyone with the key and a copy of an eligible encrypted backup
can recover its contents. Keep the key separate from that backup.

| Situation | User experience |
| --- | --- |
| Another administrator is available | Use **Link device** and select history. No recovery ceremony. |
| All administrators are lost | **Recover with key** restores the owner's identity and establishes a fresh administrator. Review and re-pair surviving devices. |
| A complete matching encrypted backup is also available | The same key opens the backup. Preview its date and contents, then restore selected history locally. No old grants, running tasks or automatic uploads. |
| Only the key or relay cache survives | Explain exactly what can be recovered. A key recovers identity. Only a surviving replica or backup can supply history. |
| The key is lost but an authorized device survives | Existing local access and sync continue. Offer an export of accessible data. No provider reset or promise of access to old encrypted backups. |

Show the date and coverage of the last verified encrypted backup separately
from sync progress. A relay receipt cannot turn into a backup success indicator.
This recovery promise applies to backups created for this identity under the
encrypted backup profile. Ordinary exports keep their existing behavior.

## 4. What crosses the boundary

The proposed [library sync profile](sync-libraries.md) defines separate
grants for System Prompts, Skills, saved Memory and Active Memory. No
conversation grant includes a global library. Portable references and
content already embedded in a shared trace retain the rules below.

| Data | Rule |
| --- | --- |
| Conversation and message graph | Replicate stable identities, parent edges, authorship, candidate groups, settled run records, terminal outcomes and portable source metadata. Include branches that are not currently selected. |
| Title, pin, model and instructions | Sync portable values and references within the authorized scope. Record the versions used for each run. Resolve account and model mappings locally before a new request. |
| Todo, Goal, plan and Compact | Sync conversation state and immutable historical snapshots. Keep each summary bound to its exact source path and covered inputs. |
| Attachments and tool results | Automatically sync text, permitted thumbnails and small attachments. Fetch large originals on demand. Let the user configure download policy. A preview never proves the original is available. Never send a device-local path as a transferable attachment. |
| Open branch, scroll, unread, drafts, local indexes and embeddings | Device-local. An explicit handoff can point at a path without changing another device's current view. |
| Independent credentials, runtime file handles, execution grants, Shell confirmation, pending actions, task triggers and live workers | Stay with their owner. Historical descriptions and outcomes cannot restore authority. |
| Presence, streaming previews and progress | Transient, read-only and replaceable. Discard stale previews after terminal history arrives. |

Sharing must not silently export a larger resource through an indirect reference.
A link to another chat, memory, file, skill or prompt does not by itself grant
the recipient access to that resource. Before sharing, distinguish referenced
resources from content already embedded in the conversation. Explain any
unavailable content. Opening history remains possible when a model is absent.
If an input required for a new request is missing, stop and offer a choice.

### Native agent trace invariant

For every shared branch, the receiver must store the full settled agent trace
using the same native conversation, run, message, segment and attachment
records as a locally generated turn. The chat renderer, tool detail sheet,
search and subsequent context builder must consume the ordinary local records.
No sync-only transcript renderer, synthetic assistant paragraph, flattened tool
summary or imported-message badge may substitute for these records.

Preserve the order and identity relationships of inputs, candidates, thoughts,
reasoning titles, assistant segments, tool rounds, call identifiers, display
targets, names, arguments, structured and plain results, summaries, errors,
timings, transcriptions, citations, generated media, compact boundaries and
attachments. Preserve the actual text, including whitespace, JSON strings,
paths and credential-like substrings inside shared content. Never redact,
truncate or paraphrase it on the synchronization path. A user choosing to
share a conversation also shares sensitive text that appears inside its trace.
Never guess missing content from an older filtered record.

Local row IDs, managed file locations and indexes may differ. Remap every
reference consistently. Preserve the original file bytes and verify the
digest before binding them. A missing file can remain pending independently
of the trace. A path in historical text grants no filesystem access.
Do not replicate request headers, separate credentials, diagnostic logs,
provider session secrets or executable permissions. Replaying history can
never resume an agent or execute a tool.

For acceptance, compare a native turn with the same turn after Android to
Windows and Windows to Android transfer, restart and replay. Normalize only
local identities, storage locations and device-local state. Compare all
portable fields and file digests. A missing field, changed argument, duplicate
branch or new execution fails the check.

## 5. Conflict rules

A **change** is a uniquely identified edit to a conversation. Two changes are
concurrent if neither includes the other in its causal history. A later edit
that has observed both can resolve both. A phone's clock, server receipt time
and message arrival order never decide whose unseen work to discard.

### Invariants

| ID | Required behavior |
| --- | --- |
| I01 · Scope | Each root has one scope at a time. Only explicit, authorized actions can expand it. No device preference retroactively changes an existing root. |
| I02 · Identity | A conversation incarnation, change, message, run and execution request each have distinct stable identities. Duplicate delivery is harmless. Reusing an identity for incompatible content is an integrity error. |
| I03 · Convergence | Replicas with the same valid changes and membership decisions derive the same shared graph and field values, including unresolved alternatives. Merge is associative, commutative and idempotent. Local view choices may differ. |
| I04 · Graph integrity | Preserve parentage, run boundaries and ordering within a run. No cycles, cross-root edges or dangling visible children. Stage missing dependencies. Isolate malformed changes without blocking unrelated conversations. |
| I05 · Intent | Preserve independent sends even when their text matches. Never concatenate concurrent commands, rewrite a sealed input or silently redirect a reply to another parent. |
| I06 · No resurrection | Explicit shared deletion closes the affected identity. Replays, stale snapshots, late workers and old imports cannot reopen it. A deliberate recovery creates a separate identity. |
| I07 · No execution on replay | Applying, restoring or indexing history cannot initiate a model request, tool, automation, remote command or completion delivery. |
| I08 · Execution ownership | One admitted Dispatch binds to at most one logical run on one target. A remote preview never acquires a local active-run slot. A terminal run cannot return to running. |
| I09 · Durability | Acknowledged local edits and pending replication work survive restart together. A receiver cannot report an edit applied before its durable state commits. |
| I10 · Access | Pairing, reading, writing, running and using tools are separate grants. A stale or unknown authorization cannot widen access or authorize a new command. |
| I11 · Media safety | Never reclaim the last required copy of a referenced attachment. Check branches, linked agents, independent copies, drafts, queues and pending transfers. |
| I12 · Honest status | Differentiate saved locally, relayed, received, applied, media available and execution complete. Only show a claim supported by the corresponding acknowledgement. |
| I13 · Peer independence | Reachable authorized peers can exchange changes directly without a fixed host. Hosting or forwarding data grants no additional membership, merge authority or execution permission. |

### Concurrent actions on the same conversation

| Actions | Required shared result |
| --- | --- |
| Both send from the same answer | Two sibling user inputs with their own descendants. Keep both devices on their current paths and expose the alternative through the existing branch selector. |
| Both regenerate the same answer | Preserve the original candidate and both new candidates under the same real input. A multi-step tool run is one generation. |
| Edit versus Edit or reply | Each edit creates a new input branch. An existing reply remains attached to its original parent. Never merge message bodies character by character. |
| Both select a branch | No shared edit. A device opening the chat without a saved selection uses a common deterministic fallback. If its selected branch disappears, return to a surviving ancestor and offer valid alternatives. |
| Rename versus automatic title | An explicit title wins over automatic suggestions. For concurrent manual titles, show one deterministic value and retain the other for recovery. A later explicit resolution supersedes the observed candidates. |
| Pin versus unpin | Apply causally later intent. Concurrent unpin wins. Pin changes do not reorder the underlying message history. |
| Conflicting instructions, Goal or model choice | Retain both alternatives. Resolve only the affected fields before the next run that depends on them. Do not alter the inputs of an active run. |
| Concurrent Todo replacements | Preserve both list versions when entries lack stable identities. Never infer identity from list position or label. Do not silently report disputed work complete. |
| Compact or Recompact versus continued chat | Preserve the original messages. Apply only a summary whose recorded inputs match the selected path. Never count overlapping summaries twice. Removing a summary removes only that boundary. |
| Delete branch versus reply below it | Hide the deleted subtree. Preserve unseen concurrent additions for explicit recovery outside the active path. Never reattach them to a different parent. |
| Delete the last visible branch versus an unseen sibling | Record branch deletion only. The chat may disappear locally while empty. The new sibling is still valid when it arrives. |
| Move to Trash versus offline edits | The deletion wins for the old incarnation. Keep concurrent work separately recoverable as specified in section 3. Never recreate the root in the Drawer automatically. |
| Delete source versus independent Fork | A committed Fork remains usable with its own references. A pending copy cannot be presented as complete. |

**Worked example.** The phone and PC both know answer M. The phone goes
offline and sends A below M. The PC sends B below M and removes B, the only
child it sees. On reconnection A still exists below M. If the PC instead
deleted the whole conversation for all devices, A cannot reopen the old root.
The deletion operation must carry the user's intended scope even when local
storage would produce identical empty tables in both cases.

## 6. Dispatch and live generation

**Sync controls who receives history. Dispatch controls who can run a request.**
The two can share paired device identities and transport.
They have different authorization, delivery and recovery rules.

### Capability ceiling and consent

Support levels through **L3**. A user may start a remote chat (L1) or continue
an authorized branch remotely (L2). An agent may invoke a restricted tool to
submit a task to a named device (L3). This does not grant general remote
session management (L4) or recursive agent delegation (L5). Limit status,
cancellation and stop operations to authorized requests and their exact runs.

The target sets **Allow**, **Ask** or **Deny** per requesting device and
capability. Distinguish direct user requests from agent requests. Authorize
generation, local files, Shell and MCP separately. Default to **Ask** for a
new request and withhold tool access until granted. No confirmation means no
approval. A denial or stricter local policy always wins. A remote agent cannot
claim user origin, bypass local confirmation or delegate onward.

### A phone asks a PC to start a new conversation

1. The phone displays the target, audience and requested capabilities. It saves
   one request ID with the immutable input, target installation, scope and
   attachment references. Show one pending item. Do not start a local run.
2. The PC checks the authenticated sender, current permissions, audience,
   expiry, input, model and dependencies. Apply the target's consent rules.
   Acceptance requires the intended target online. No unattended offline
   queue or automatic rerouting.
3. The target durably binds the request to the root, input and run before
   starting work. A repeat of the same request returns its existing receipt.
   A different payload with that ID is rejected. Admission and cancellation
   are serialized on the target.
4. The phone reconciles its pending item with the accepted history by request
   ID. It can disconnect without cancelling the PC's work. The PC may publish
   read-only previews. Closing a preview or losing presence never proves a stop.
5. A completion receipt may precede the transcript. Show **Completed · Syncing
   result** until the content arrives. If history arrives first, show the
   existing result once. Delayed receipts cannot regress a terminal state.

### Failure and permission boundaries

- A synced conversation may contain independent runs from different devices.
  Each owner retains its own local admission limit. A shared history entry
  cannot reserve another device's worker, trigger guidance or make it busy.
- Replaying a tool call, subagent completion, Task, Loop, title or Compact
  record has no execution effect. A local execution grant does not transfer
  with the history. Remote tool use needs separate, target-enforced permission
  that also limits child agents. No implicit elevation or onward delegation.
- **Cancel** applies to a pending request. An earlier cancellation blocks
  later admission of that request. **Stop** targets the exact accepted run.
  A late Stop never cancels a subsequent run. A finished run keeps its outcome.
- A timeout means the result is unknown. Reconnect and query the same ID.
  If the target crashed after a possibly irreversible external call, reconcile
  with that service or surface uncertainty. Never blindly replay it. Local
  deduplication cannot guarantee exactly-once effects at an external service.
- Deleting history is not evidence that execution stopped. On learning of
  revocation or shared deletion, the target blocks new work under that authority,
  attempts to stop affected work and suppresses further unauthorized delivery.
  Report any uncertainty about work already performed. Preserve deduplication
  evidence for as long as an old request can be accepted.
- **Continue on another device** must bind to the exact selected path
  and input versions. If the target lacks access, is busy or cannot reconstruct
  the context, report why. Never silently share the entire source, change models,
  append to another head, create a Fork or choose a different target.

## 7. Offline operation, privacy and recovery

### Peer-to-peer sync and optional availability

**No official infrastructure.** Pairing, discovery, coordination, key recovery,
sync, relay and Dispatch must work without an Agora-operated server. Never
bootstrap or fall back to an official endpoint, including rendezvous, STUN,
TURN, push, time or a hosted device directory. Use local discovery, explicit
addresses, user-managed networks and optional self-hosted relays. The protocol
and formats are public. Independent clients need no registration or vendor key.
Separate feedback and crash reporting must never be prerequisites, carry
protocol traffic or receive protocol identifiers, payloads or secrets.

See [End-to-end transport v1](e2e-transport.md) for the wire contract.

Direct exchange is the baseline. A reachable pair can synchronize without a
designated primary, an official server or an elected always-on device. Local
writes never wait for a particular host. Devices independently verify and
merge the same changes regardless of the path they took.

| Role | What it can do | What it cannot infer from this role |
| --- | --- | --- |
| Ordinary peer | Read and exchange its authorized conversation replicas when reachable. | Access to other roots or permission to run a task. |
| Always-on peer | Any capable device can opt in to stay available and forward authorized changes between non-overlapping sessions. | Extra access, priority in conflicts, automatic Dispatch authority or a promise of uninterrupted availability. |
| Optional self-hosted relay | Store and forward encrypted, recipient-bound data without joining the conversation. | Content keys, a vote on history, permission to run commands or proof of recipient delivery. |

**Example.** A phone sends an edit to a trusted desktop and disconnects.
Later a laptop receives it from that desktop. If the desktop goes offline,
the phone and laptop can still exchange changes whenever directly reachable.
If the desktop was excluded from this chat, it cannot fetch the chat as a
replica. Its owner could separately host a relay that forwards only ciphertext.
Running both roles on one computer never combines their permissions.

With no direct path or available intermediary holding the missing changes,
show pending sync and retry later. A peer can supply only data it retained.
An always-on peer with a thumbnail cannot serve an absent original. A relay
receipt never means a peer applied the edit or accepted a Dispatch request.
Disabling always-on operation does not unpair the device or remove history.

### Durability and recovery

- Reads and ordinary local edits work offline. On reconnect, validate current
  access before sending queued changes. If authorization was lost, preserve
  unsent work locally under the applicable policy and explain the blocked sync.
  An outage on one root must not stall catch-up on other roots.
- End-to-end encryption covers conversation content, directory titles,
  attachments and command payloads between authorized devices. Treat relays as
  untrusted. Detect replay and conflicting identities, and reject invalid authors.
  Delivery metadata may remain observable. Model requests still disclose their
  inputs to the provider selected by the executing device.
- An incoming record with a missing dependency remains pending. A high sequence
  number alone cannot acknowledge a gap. Applying remote changes must not emit
  an endless chain of equivalent local edits.
- An authorized new device starts from authorized history and then receives later changes.
  A snapshot must preserve deletion barriers, unresolved alternatives and its
  causal coverage. Log compaction cannot forget deletions solely because a
  timer expired. A retired replica must rejoin before submitting stale work.
- New device enrollment and backup recovery require a fresh replica identity.
  Never restore command authority, a runnable inbox or old sequence counters
  from a portable archive. Identical local IDs alone do not establish common
  origin. Quarantine ambiguous collisions or keep them as independent copies.
- Sync media separately from chat text. Display placeholders for missing files,
  verify content before use and resume interrupted transfers. Avoid exposing
  cross-conversation content equality to the relay. An unknown or incompatible
  access rule must block affected operations until understood.

## 8. Acceptance scenarios

These are release criteria for future implementations. Use isolated profiles,
synthetic chats and fake workers. Run each two-device case with Android and
desktop exchanging roles where supported. Repeat synchronization with reversed
delivery, duplicated records, interruptions, clock skew and a third stale replica.

| Case | Exercise | Expected observation | Rules |
| --- | --- | --- | --- |
| T01 | Pair with local history, toggle the new-chat preference twice, search and filter. | No old chat uploads. New chats keep the choice at creation. The other device's preference stays unchanged. | I01 |
| T02 | Stage a private file on New Chat, change defaults elsewhere, reject the send and restart. | No shared title, empty chat, draft or media. No broader scope on retry. | I01, I09 |
| T03 | Share an existing chat with several branches and an agent. Pause and resume while editing offline. | All eligible branches and agent records catch up once. No new generation or completion delivery. | I03, I07, I09 |
| T04 | From one answer send identical texts independently, edit an old input and regenerate twice. | Distinct inputs and candidates survive. Each client keeps its path. No duplicate run on replay. | I02, I03, I05 |
| T05 | Deliver a child before its parent, then send an incompatible change with the same ID. | No visible orphan. The conflict is isolated. Other chats still converge. | I02, I04 |
| T06 | Repeat the example in section 5 with both deletion intents, then restore an old snapshot. | An unseen sibling survives branch deletion. A deleted root stays closed. | I05, I06 |
| T07 | Pin, rename manually and auto-title concurrently. Change Goal and Compact on divergent paths. | Stable metadata, manual title retained, disputed inputs reviewed and no unrelated summary applied. | I03, I05 |
| T08 | Fork a chat with shared media, remove the source locally, then delete the original everywhere. | The Fork still opens. Eviction never propagates as deletion. Pending transfers retain needed content. | I01, I06, I11 |
| T09 | Deliver the same Dispatch twice. Lose the first acknowledgement. Reverse history and receipt delivery. | One pending item becomes one chat and one target run. No source execution. Progress stays truthful. | I02, I07, I08, I12 |
| T10 | Cancel before delivery, send Stop after completion and interrupt a target during a tool call. | No cancelled admission, no later run stopped and no blind tool retry. | I07, I08 |
| T11 | Revoke a device while it is offline. Reconnect with stale grants and a restored archive. | No automatic new authorization, replayed command or upload to a broader audience. | I06, I10 |
| T12 | Interrupt local commit, receipt persistence and media download at each boundary. | No acknowledged edit lost, premature applied status or use of an unverified attachment. | I09, I11, I12 |
| T13 | Pair a new device under each history option. Exclude it from one root and deliver a delayed edit to that root. | Only selected eligible history arrives. The future-only device sees no later replies to earlier roots. No exclusion is bypassed. | I01, I10 |
| T14 | Send an edit from phone to desktop. Disconnect the phone and connect the laptop. Then switch off the desktop and reconnect the other two peers directly. | The edit reaches the laptop. Direct sync continues without the desktop. Repeating the same change through the relay creates no duplicate. | I02, I03, I13 |
| T15 | Exclude the always-on device from a chat. Run a separate relay on that host and disconnect all other peers in turn. | Only the relay can hold the excluded chat's ciphertext there. No content keys, visible replica or execution privilege are granted. With no path, edits stay pending. | I10, I12, I13 |
| T16 | Delete while a replica edits offline. Reconnect during the 30-day window, then repeat after early permanent deletion. | Trash and the separate recovery record never resurrect the original. A stale delivery cannot reset the deadline or republish purged data. | I06, I11 |
| T17 | Allow direct user requests, deny agent requests and require Shell approval. Then permit one L3 request and attempt onward delegation. | The target enforces each grant independently. No implicit Shell access or L4/L5 authority. | I07, I08, I10 |
| T18 | Sync a thumbnail, a small file and a large video. Disconnect the only holder of the original. | Text and small files remain usable. The missing video stays visibly pending when requested. No request silently omits a required file. | I11, I12 |
| T19 | Block all vendor domains, disable reporting, pair on LAN, sync through a user mailbox and run a direct Dispatch. Remove every route. | No official endpoint is attempted, even during failures. Authorized direct operations work when reachable. Offline edits wait and an unreachable target cannot accept work. | I07, I12, I13 |
| T20 | Pair a member, attempt self-promotion, promote from an administrator, revoke the first device and try removing the last administrator. | Only the authorized changes succeed. No recovery prompt, implicit history grant or remote execution grant. | I01, I10, I13 |
| T21 | Lose every device. Restore with one key and a matching complete encrypted backup. Repeat with another owner's backup and with only a relay cache. | The first restores identity and selected history. The others never claim history recovery. No inbox, device grants or jobs come back. | I06, I07, I10, I12 |

## 9. Decisions still open

These choices require product or protocol review before the affected feature
ships. The defaults above permit design and testing without presuming consent.

| Decision | Constraint already settled |
| --- | --- |
| Membership and recovery review | Validate administrator conflicts, one-key disaster recovery and encrypted backup completeness. Preserve per-root exclusions. |
| Deletion and compaction | Define how devices agree on the 30-day deadline under clock skew, protect late local additions, retire replicas and collect encrypted storage safely. |
| Peer reachability and resources | Review user-operated NAT traversal options, deployment quotas, background lifetimes, mobile data limits and the configurable small-file threshold. |
| Delivery extensions | Decide whether to add expiring offline commands or temporary result-only handoff. The first edition requires online acceptance and stops at L3. |
| Interoperability | Define the application change payloads, stable tie-breakers and Kotlin/C# graph fixtures above the transport. Verify the published transport vectors on both platforms. |
