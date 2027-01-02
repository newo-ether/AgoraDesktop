# System Prompts, Skills, saved Memory and Active Memory

**Two-device CRDT profile L1 · 2026-12-21 · Android and Desktop**

This document specifies the target behavior. See the [implementation and
qualification record](sync-library-implementation.md) for current limits, wire
details and verification. The [v5 conversation profile](sync-text-prototype.md)
stays in force. This amendment owns replication of four global resource types. The
[conversation contract](crdt-sync.md) owns history and embedded trace. The
[transport contract](e2e-transport.md) owns device trust and secure delivery.
The Android generation, Skills and archive contracts still govern local use.
WebUI projects its host's committed state and owns no replica or device identity.

## 1. Scope and consent

One paired phone and one computer can independently edit the same libraries
offline. Each category has a separate bilateral grant. A device may share
Skills without sharing a single memory or conversation. The following are
proposed defaults, including for pairs already sharing every chat.

| Device Sync → Libraries | Grant includes existing and future eligible entries | Never implied |
| --- | --- | --- |
| System Prompts | Named custom templates and explicitly customized copies of defaults | Selected default, per-chat or Task selection, platform stock templates |
| Skills | Saved Markdown files, names and descriptions | Read/modify switches, permission to follow instructions, an Active Skill |
| Saved Memory | Saved Markdown files, names and descriptions | Active Memory, search indexes, embeddings, access settings |
| Active Memory | One current text and any unresolved concurrent versions | Saved files, append log, settings or automatic injection |

All four switches start off. Granting a category includes subsequent writes by
the user and authorized local tools, even in an unshared chat. This is a material
privacy boundary. Show it before consent. A person wanting to keep even one
ordinary entry private should leave that category off in L1. Individual grants,
one-way mirrors, cloud routing and multi-device forwarding are out of scope.

Consent must name the peer, category, initial local count and bytes, future
edits, propagation of deletion and possible use by models under current local
permissions. Show a separate warning for Active Memory and currently selected
prompts. A peer can change what a future request sends. Never grant by pairing,
import, restore, enabling a tool, syncing a root, accepting a subagent, reading
a catalog or inserting a variable. Only native device settings can grant or
revoke. A tool, generated page, WebUI client or received message cannot consent.

### Grant lifecycle

1. **Off → proposed.** Either owner may initiate. Send only authenticated
   control data for the category. No names, hashes, counts or contents cross
   until both devices have accepted. Decline returns to Off.
2. **Proposed → active.** Each side persists a fresh random grant contribution
   and its acceptance of the exact pair, category, profile and both contributions.
   Order contributions by device ID. The two confirmations bind the same epoch.
   Simultaneous proposals use one outstanding contribution per side. A changed
   proposal invalidates old acceptance. Persist the grant before inventory.
3. **Initial reconciliation.** Snapshot through the native owners off the UI
   thread. Record a durable change cursor before scanning. Compare revisions
   before publishing each item and drain intervening edits. Require an explicit
   choice for pre-existing collisions. Never interpret an empty device as a wipe.
4. **Pause** stops transfer in both directions locally. Retain revisions, scope
   and queued changes. Resume the same epoch after both peers permit transfer.
   Lack of connectivity behaves like a pause for delivery. Local edits still work.
5. **Stop syncing** on either side retires this epoch immediately there, cancels
   in-flight publication, keeps local copies and queues a signed retirement ahead
   of all later content. The other side stops on receipt. Offline revocation
   cannot recall delivered data. Neither a late acceptance nor a late ACK reopens
   a retired epoch. A switch records local intent. On peer withdrawal or a
   changed contribution, an enabled device atomically replaces its agreement
   with one fresh pending proposal. Only a local stop, import or Forget clears
   local intent. With both switches on, devices automatically exchange fresh
   bilateral confirmations before any content. Re-enable requires review
   of both current libraries, including copies retained after stopping.
6. **Forget device** retires all grants for that pair. Invalidate session keys,
   cursors, mappings and receipts under the existing pairing owner. Clear private
   transfer staging. Retain ordinary content and detach recoverable conflicts
   into local review. Never transfer these unresolved copies on a new enrollment
   without a choice. Keep enough retirement evidence to reject old traffic.
   Pausing, stopping or forgetting never deletes a peer's library.

Persist one current epoch and a durable retirement fence per category.
Control retries reuse the same identities. A retirement wins against a
concurrent pause, resume, delayed confirmation or content commit for the
same epoch. Serialize grant checks and the publication decision under the
same scope fence. A completed decision before retirement remains a local
copy. After retirement, reject old requests even if both file hashes still
match. Do not wait for a peer to acknowledge local revocation.

## 2. Data model and native fidelity

Scope every replicated object by `(roster, category, epoch, objectId)`. Use the
existing two-member roster commitment, two fresh 32-byte contributions and a
random 32-byte object ID. Actor order is unsigned byte order of the two enrolled
device IDs. Reserve the all-zero object ID exclusively for Active Memory. Give
every other object a fresh nonzero ID. Identity survives edits, renames,
restarts and receipt loss. A duplicate action creates a different object.
Local prompt UUIDs, list positions, paths, names and checksums cannot establish
identity. Store a unique binding both ways. Identical-looking records may be
intentional copies.

| Category | Independently mergeable registers | Atomic value |
| --- | --- | --- |
| Prompt | title, template | Template contains ordered system, user and assistant item arrays together |
| Skill | name, description, body | Markdown body |
| Saved Memory | name, description, body | Markdown body |
| Active Memory | body | Entire text, including an intentional empty string |

**Prompt.** Each item is an ordered pair of kind (`CUSTOM` or `PREDEFINED`)
and exact string value. Retain whitespace, duplicate text, literal braces,
unknown variable identifiers and role boundaries. Array position preserves
order. Editor item IDs stay local. Convert legacy content and prepend/postpend
wrappers once through the existing normalization rules. Each message wrapper
must contain exactly one structural `PREDEFINED/prompt` item. A literal of the
same spelling is text. Reject malformed wire structure. Never normalize an
incoming invalid wrapper into a different instruction. Unknown variable names
round-trip unmodified. If runtime meanings differ, mark the template unavailable
for new use until supported or edited. Never serialize compiled output, example
values, live model IDs from resolution or a built-in migration flag.

Android and Desktop stock v7 share the opening sentence and the next line,
`Current model ID: {{current_model_id}}`. Store the variable as a PREDEFINED item,
resolve the selected model name per request, and keep native device and media guidance
specific to each client. For revision 6, only exact v6 stock may migrate. Do not
upgrade accepted older text, renamed templates or edited wrappers.
Only an exact known unmodified built-in with
verified local provenance is excluded. A user edit or explicit duplicate makes
a portable custom template. Do not infer stock status from the title or one
matching section. An incoming custom template matching old default text must
survive future startup migration. Preserve the local selected ID on update.
Do not auto-select the first received item or silently substitute another
prompt after deletion. Existing unresolved explicit references require local
reselection before use. A new received prompt gets a fresh local ID. A later
stock update cannot emit a shared edit.

**Files.** Preserve valid UTF-8 text exactly, including line endings, trailing
newlines and literal paths in content. Hash canonical bytes, never host paths.
Treat absent description as empty. Send the final result of a successful CRUD
or exact-once patch. Never transmit a tool call to re-execute, a metadata JSON
file, catalog rendering, directory listing or resolved link. No path in the
content is an instruction to fetch another file.

**Active Memory.** Distinguish uninitialized, present nonempty and explicitly
cleared. No file on first enrollment means no candidate. An existing empty
file supplies an empty candidate unless the owner can prove it was only an
initial placeholder. A read error is never absence. Append, prepend, patch
and replace run once locally under the existing validation rules. Publish the
resulting text. Concurrent replacements, including append versus clear, retain
both results. Never concatenate instructions or replay an append on retry.
An explicit clear writes a present empty body. There is no second singleton.

### Enrollment and names

- For each initial non-singleton inventory persist a local provisional handle
  and native revision. Two independently existing records have distinct IDs
  even when byte-identical. Before first publication, show same-title prompts
  and colliding filenames side by side with a local diff. Allow keep both,
  choose one or link as versions of one item. Linking requires both owners'
  confirmation of the exact two revisions and a common new ID. Each device
  seeds its version independently under that ID. Reserve and retire provisional
  handles in the same enrollment record. Never relink published identities.
  If either revision changes, repeat review. Choosing one after linking is a
  normal causal resolution. Two nonempty Active Memories always use the singleton.
  Persist the agreeing pair of handles and revisions before allocating dots.
  Repeat offers must recover the same mapping after a crash. An undecided
  collision holds only those items. An empty target accepts other eligible
  entries without a destructive replace. An object created after the initial
  scan watermark goes through the ordinary create and collision rules.
- Keep both same-title prompts with distinct IDs and disambiguate in the picker.
  File namespaces are distinct for Skills and saved Memory. Validate one basename
  ending in lowercase `.md`. Normalize the suffix at local enrollment only.
  Reject traversal, absolute paths, separators, control characters, Windows
  reserved characters/device stems, empty stems, leading/trailing whitespace,
  trailing stem dots and names escaping either manager. Reject symlink/reparse
  traversal at publication too. Never silently sanitize inbound names.
- Compare collision keys by NFC, Unicode 15.1 default full case folding, then
  NFC, using identical tables on both peers. Preserve original display spelling.
  A stricter filesystem collision blocks local publication. For distinct IDs
  colliding after an offline create or rename, preserve both revisions in private
  storage. Exclude the ambiguous name from catalog and tool lookup. Resolve by
  renaming or explicitly deleting one ID. No arrival-order suffix or overwrite.
  A case-only rename uses a journaled temporary name. Renaming two objects to
  swap names must use a temporary local path outside the visible library.

## 3. Convergent state and writes

L1 is a state-based map of independently replicated objects. Each field is
a causal multi-value register. Text is atomic at the boundaries in section 2.
This gives lossless concurrent variants without interpreting arbitrary Markdown
or prompt syntax as a collaborative text-editing language.

### Representation

For each object store a two-component version vector `V = [A,B]`, initially
`[0,0]`, and a set of live dots per field. A dot is `(actor, sequence)`.
Sequence is a positive signed-64-bit-range integer, allocated **per object**
by its actor, strictly increasing by one from its durable component. A
component covers a contiguous prefix. Never use wall time, file mtime,
Run IDs, per-process counters or conversation frontiers to prove coverage.

Each field entry is `(dot, immutableValueRef)`. A write may use one dot for
several fields. For a given field and dot the value is immutable. Include a
special existence register `life` written on every mutation. Its value is
`deleted` or `live(fullRecordRef)`. A live record references the complete
post-edit object, sharing blobs with ordinary fields. It is recovery evidence
for concurrent deletion. Normal projection uses the field registers. A
rename cannot silently write back an old body from that record.

A complete object state includes its vector, **every** surviving field dot,
life dots and all referenced immutable bytes. An omitted object conveys no
information. A partial field set must never advance an object vector. Missing
blobs, invalid types, vector overflow, an unknown writer, a dot outside the
vector or incompatible duplicate values block that object before join.
Reject claims beyond the receiver's own durable issuance watermark for its
actor. Detect equal-vector divergent states and counter rollback. Quarantine
the object, retain evidence and request re-enrollment if issuer continuity
cannot be recovered. Do not reset a counter in place.

Validate state shapes independently of the merge. A writing actor's latest
field dot cannot exceed its issued sequence. Every maximal life dot must be
at the corresponding actor's vector component. For any field written at
that same live dot its reference must match the recovery record. A deleted
dot carries no field payload of its own. A live recovery record must have
exactly the fields of its category, even when an opposing deletion removed
some ordinary field dots. A vector alone never proves a state is complete.

### Local transition

Serialize writes through the category owner. Check the current epoch and
expected editor/tool base. If it changed, retain the unsaved proposal locally
and show a diff or return a stale-edit error to the tool. Do not mint a
causally newer overwrite from a stale buffer. No-op saves issue no dot.

1. Copy the complete current state. Increment this actor's component exactly
   once. Persist the new sequence with the write.
2. Create initializes every applicable register. An edit replaces only the
   changed fields with the new dot and their new exact values. A rename
   preserves body and description dots. Every such write replaces life with
   one live dot and its recovery record. For unresolved content require an
   explicit resolution before ordinary writes. A name collision alone permits
   rename or deletion by exact ID through the review UI.
3. A shared delete replaces life with one deleted dot and removes all observed
   field entries, keeping the vector. A second observed delete is a no-op.
   An ordinary edit cannot target a known deleted object. Active Memory uses
   clear instead. Deleting a local file outside the owner is a repair condition,
   never a shared delete.
4. Persist the new complete state and dirty revision with local publication.
   A remote join emits no new dot. A local tool mutation follows the same
   transition as Settings. No echo from migration, cache refresh or replay.

### Join

For each corresponding field, including life, join two complete states
`(V,X)` and `(W,Y)` with the following rule. Membership compares the dot
within the field after checking immutable commitments.

```text
covered(V, d) = V[d.actor] >= d.sequence
K = componentwise_max(V, W)
Z = (X intersect Y)
    union { e in X where !covered(W, e.dot) }
    union { e in Y where !covered(V, e.dot) }
return (K, Z) for all fields together
```

An absent dot below a covered prefix was superseded. An absent concurrent
dot survives. Never discard a dot solely because another candidate has equal
bytes. Group exactly equal values for display while retaining their dots.
Each actor can contribute at most one surviving dot per register. Sort
entries by actor then sequence for encoding. On valid states the join is
commutative, associative and idempotent. Local projections, acknowledgements
and UI ordering cannot change it. One-way delivery can leave the sender
behind. Only a reverse exchange brings it up to the joined state.

| Life after join | Field state | Visible result |
| --- | --- | --- |
| Only live | One distinct value per field | Publish combined fields under the existing identity |
| Only live | Multiple distinct values in a field | Keep all candidates, require review of that field |
| Only deleted | Empty fields | Hidden tombstone, release unreferenced payloads after local recovery policy |
| Live and deleted | Possibly incomplete fields | Hide from normal use, retain the complete concurrent live record for review |
| Empty | No issued state | Absent. Any other nonempty state without life is invalid |

Validate full live states before use. An edit concurrent with a tombstone
can lose unchanged field dots covered by the delete. Never manufacture a
body from defaults. For that conflict the complete surviving live record
supplies the recoverable version. A conflict is durable data, not a transient
delivery error. Never choose instructions by arrival order or actor priority.

### Resolution, removal and retention

Display both candidates with device labels, field diffs and a preview of
the final document. Permit selecting one, manually editing a merged value
or saving a copy with a new ID where the category supports multiple items.
Copying alone does not resolve the original. For a singleton offer keep,
manual merge or clear. For delete versus edit offer confirm deletion,
restore the whole record under the same ID or save a new copy and confirm
deletion. Guard destructive actions with explicit confirmation. A resolution
is one new write against the exact reviewed vector, replacing every disputed
field and life. Restore rewrites **all** fields. A stale review must refresh.
Two offline resolutions can conflict again. Equal resolved bytes display once.

Ordinary Delete in a shared library explicitly says it propagates to both
devices. A tool may delete only with the existing local authority and a
separate local confirmation of the shared impact. Clearing Active Memory
needs the equivalent disclosure. This adds no tool permission. L1 has no
per-item local hide inside a continuously shared category. To keep a local-only
copy or remove one side's data, stop that category first. Existing conversation
Remove from This Device, Trash and recovery semantics remain untouched.

Keep the compact deleted life and vector for the entire epoch, even after
both peers acknowledge. A later create with the same name receives a fresh
ID. Never garbage-collect tombstones by time or peer silence. Release a blob
only after checking receiver staging, retained conflicts, unsent snapshots,
publication journals and local recovery pins. A shared deletion cannot erase
previous backups, embedded traces or a peer's detached copy.

### Worked example

Both devices start with a saved memory at `[1,0]`, all fields from A1.
A renames it at A2. B replaces its body at B1 based on `[1,0]`.
Joining `[2,0]` with `[1,1]` produces `[2,1]`, name A2, description A1,
body B1 and live markers A2 and B1. Replaying A1 changes nothing.
If A2 were a delete instead, B1 would survive alongside that deletion.
Recovering B1 needs its full record, including the unchanged name. Confirming
deletion at A3 creates `[3,1]` with only a deleted A3. Replaying B1 cannot
resurrect it. See [synthetic cases](sync-library-cases.json).

## 4. Transport and durable checkpoints

Keep the enrolled pair and the existing authenticated channel. Never append
library data to a v5 frame. The proposed signed **hello 6** negotiates L1
in both directions while retaining generation inventory 5 for conversations.
A v5-only peer gets Upgrade required before any v6 write. Do not auto-unpair,
start a second listener, downgrade an active grant or infer support from an
app version. Ship both readers together. Until enabled, both builds continue
to use v5. Wire tag allocation, transcript fixtures and conformance vectors
belong in the transport schema before implementation goes live.

### Logical records

Use the transport's deterministic CBOR profile, definite lengths and existing
signed-record verification. The following arrays define L1 payloads inside
that envelope. They allocate no existing history frame numbers. Reject unknown
required fields, duplicate IDs or actor entries, noncanonical ordering,
malformed UTF-8, trailing bytes and out-of-range lengths before allocation.

```text
scope    = [1, roster, category, contributionA, contributionB]
key      = [scope, objectId]
ref      = [type, byteCount, sha256(canonicalValueBytes)]
entry    = [actorIndex, sequence, ref]
register = [fieldTag, entriesSortedByActor]
state    = [key, [counterA,counterB], registersSortedByTag]
revision = sha256(canonicalCBOR(state))
offer    = [key, revision, encodedStateLength, vector]
getState = [key, revision]
want     = [key, revision, ref, verifiedPrefixBytes]
chunk    = [key, revision, ref, offset, bytes]
receipt  = [key, originalSender, offeredRevision, joinedRevision, joinedVector, status]
```

Category tags 1–4 follow the table in section 1. Actor indices 0 and 1
follow section 2. Field tags 0–5 are life, title, template, name, description,
body. Encode every applicable register, including empty ones. Value type
0 is the CBOR array `[0]` for deleted or `[1, [[fieldTag, ref], ...]]` for
a complete live record in tag order. Its references exclude life. Type 1
is raw UTF-8 text. Type 2 is CBOR `[systemItems,userItems,assistantItems]`
with items `[0,text]` for CUSTOM and `[1,name]` for PREDEFINED. No recursive
references. Verify all types, lengths, digests and the complete set of
reachable values. A signing context binds the L1 purpose, roster, actor,
audience, exact epoch and record kind. No hash authorizes a fetch.

### Exchange order

1. Revalidate the pair and process retirements and bilateral confirmations
   before data. Reject a proposed/paused/retired scope at every content
   boundary. A paused link may process revocation control only. Keep
   conversation lifecycle priority and alternate bounded conversation and
   library pages. Android offers first, then Desktop. Rotate categories and
   object IDs after each attempt so a bad object cannot starve later work.
2. Offer dirty complete-state descriptors plus unacknowledged tombstones.
   The receiver requests a missing state by key and revision, verifies the
   signed state and requests only missing reachable references. Name or
   description changes should reuse already present body bytes. No directory
   scan of chat history or re-export of a Run. A fresh grant starts with
   empty checkpoints. A page omission means nothing.
3. Recheck scope, offered revision and the exact requested reference on each
   chunk. Stage by pair, epoch, object, revision and reference. Resume only
   against a fresh matching offer and verified prefix. Reject gaps, overrun
   and contradictory duplicates. Verify final size and digest before use.
   Invalid framing or authentication closes the session. Isolate a validly
   framed unsupported or oversized object and continue independent objects.
4. Re-read current local state under the owner, join and durably publish
   or durably isolate a valid conflict. A racing local edit participates in
   the join. Never install a precomputed merged snapshot over it. Issue a
   signed receipt only after the recovery point in section 5. Record status
   `applied` or `stored-conflict`. The latter stops redundant byte transfer
   while leaving review visible. Unsupported, corrupt, out-of-space and
   failed writes get no positive receipt.
5. Accept a receipt only for the exact issued offer, peer, scope and revision.
   Its vector must cover the offer. A receipt proves delivery of that version,
   never possession of the peer's joined state by the sender. If revisions
   differ, request the reverse offer. A late receipt cannot clear newer edits
   or an unresolved review. Keep incoming and outgoing checkpoints distinct.
   Inbound-only adoption of the identical revision needs no echo write.
   When A offers X and B replies with joined Y, A may mark X delivered.
   It must still fetch Y. If A has advanced to Z meanwhile, join Y with Z
   and offer that result when it differs from Y.
6. A cached receipt requires intact committed state, current grant and all
   necessary files. Lost checkpoints trigger an inventory comparison.
   A damaged receiver can explicitly request state or blobs again even after
   an ACK. A durable repair request overrides sender skip logic. Rebuild
   missing caches from trusted state. Never use timestamps as delivery anchors.

### Proposed first-profile budgets

| Unit | Upper bound and handling |
| --- | --- |
| File name / prompt title / description | 240 / 4,096 / 16,384 UTF-8 bytes. Reject unsupported values intact |
| Markdown, Active Memory or encoded template | 1 MiB each. At most 4,096 items total per template |
| Object state / transfer frame / data chunk | 64 KiB / 1 MiB / 256 KiB. Count outer framing in frame limit |
| Inventory page | 128 object descriptors or 512 KiB, whichever comes first |
| Direction per scheduling turn | 4 MiB of payload, resume remaining chunks next turn |
| Private incomplete staging per pair | 16 MiB, one active object per direction. Evict only uncommitted verified prefixes |

Preflight lengths with checked arithmetic, count actual streamed bytes and
cap object work by the fixed register, writer and reference counts. A valid
object with conflicts can span turns. Never truncate, replace a large value
with empty content or introduce upload limits on unrelated local-only CRUD.
Show the exact blocked item and reason. Keep a failed local change dirty.
Measure these proposed budgets against real storage and desktop settings
limits with synthetic data before freezing the profile.

## 5. Persistence, process death and backup

Keep the existing resource owners. Android uses SettingsSystemPromptStore
(DataStore), SkillManager and MemoryManager. Desktop uses DesktopRuntime's
prompt settings and InstructionFileStore instances for Skills, Memories
and ActiveMemory. Active Memory maps to the single `active_memory.md`.
Never enumerate its parent as another saved library. Desktop pure join code
belongs in Agora.Runtime, persistence in Agora.Storage and exchange scheduling
in Agora.Execution. Android uses core:model for pure state. WebUI and native
editors submit commands through the same host owners.

Use private durable metadata for scope lifecycle, actor issuance, object
bindings, state refs, local generation, pending publication, dirty/outgoing
and received checkpoints, repair flags and unresolved review records. Keep
payloads in private immutable files under the native owner. Do not move
Skill bodies into Room, store an entire settings dump as a replica or use a
file watcher as the source of edits. Index pending items by scope and ID.
All writes including model tools, WebUI, editor saves, rename, Clear and
import must pass through the relevant owner. Detect divergent unmanaged
bytes before overwriting and surface a local repair choice.

A SQL transaction cannot atomically replace a file and edit DataStore.
Require the following recoverable protocol or an equivalent proven one.

1. Validate expected native revision and scope. Prepare exact new bytes,
   metadata and recovery copies off Main. Flush private temporary data.
   Store an intent with old/new revisions, expected owner generation,
   reserved dot if local, paths derived locally, content refs and planned
   mapping, catalog and checkpoint changes. Never reuse an exposed dot.
2. Under the per-owner publication gate recheck generation and permission.
   Fence readers of the affected generation. Publish using atomic replacements
   and a durable generation marker. Include filename changes and matching
   description metadata. A conflict publishes the review state and withdraws
   ambiguous content from normal lookup together. Readers observe one
   coherent generation or wait off Main. No new provider request can capture
   half a document or mismatched catalog metadata.
3. Finalize the intent, state, mapping, dirty marker or received checkpoint
   together. Release the gate, invalidate affected caches once, then notify
   observers and acknowledge. A crash after commit and before ACK is replay.
   A no-op replay does not increment catalog revisions, rewrite files or
   create a sync loop.
4. Recover outstanding intents before exposing affected resources on startup.
   Before publication, discard an unissued intent or finish it under the
   original authorization. After partial replacement, complete from verified
   staged bytes or restore the last complete generation. A revoked inbound
   intent cannot newly publish. Unknown mixed bytes are quarantined for
   repair. Never guess deletion from a missing metadata file or read failure.
   Counter continuity, local unsent data and detached review survive restart.

Native exports and automatic backups follow the archive contract. Export
only normal committed content. Exclude pairing grants, mappings, revision
journals, tombstones, detached review, pending staging, receipts and transport
secrets. Warn that unresolved candidates need separate review before export.
A backup cannot restore a device writer identity. Suspend affected grants
before Replace import and retire them on successful replacement. A failed
import must restore the old generation before resume. Merge import stages
new or replaced entries for explicit review before sharing. Preserve existing
bindings for untouched entries. Re-enrollment after reinstall or restore
uses fresh authorization and IDs. Missing rows never synthesize remote deletes.

## 6. Reading, generation and execution boundaries

Delivery does not authorize use. Once a valid unambiguous revision is
published, existing local access and explicit template placement determine
its effect. A shared change to the content of a locally active template
can affect later requests. It never selects that template on a new device.

| Event | Required local behavior |
| --- | --- |
| Receive a custom prompt | Preserve native structured editing. Leave active, draft, Task and conversation selection unchanged. Validate explicit IDs before dispatch |
| Receive a Skill or saved memory | Publish through its manager. Recompute only affected name/description catalogs. Invalidate body reads independently. Never put the entire body in a catalog |
| Receive Active Memory | Invalidate its revision once. Resolve only at an explicit authorized variable or authorized tool read |
| Receive a conflict | Show review. Exclude ambiguous files and their names from tools/catalogs. If the selected template or required Active Memory is unresolved, block that dependent new request with a local choice. Unrelated chats continue |
| Peer changes access preferences | No replicated operation. Keep local read/modify switches, model mappings, tool consent and permissions |
| Stop a chat, remove a child, clear conversation Trash or change Plan | No library mutation, implied grant, tombstone or receipt |

- Capture an immutable template and the authorized Active Memory, memory
  catalog and Skill catalog inputs once per ordinary Run using a coherent
  read of published generations. Recheck revisions if capture overlaps
  publication. Never hold a gate across provider or tool I/O. Tool continuations
  and retries reuse this prefix. Other dynamic variables follow ordinary
  request and message timing. A later Run observes the new versions.
  A queued draft has no authority to freeze or export resolved values.
- Explicit file tools still read current authorized content. If a requested
  file vanished, was renamed or became ambiguous, return a typed unavailable
  result. An in-flight tool write must compare the read revision before
  publishing. Never apply an old patch to a new name occupant. Reject a
  stale local edit without losing the editor buffer. No received update
  launches a tool, activates a Skill, admits a Run, triggers a Task or
  resumes a subagent. These rules apply to local, WebUI and automation entry
  points, including Tasks, Loops, Compact and agent Runs under their own
  ordinary admission contracts.
- Keep both catalogs, Active Memory, item order in the editor UI, selected
  prompt and per-chat overrides conceptually separate. Sync the three
  **template array orders** only. A shared template containing a variable
  never implies sharing its resource. Missing local permission still gives
  the ordinary disabled projection. Never add hidden text or modify a frozen
  Compact, trace or historical request.
- An authorized conversation can already contain exact tool arguments,
  results or embedded excerpts, including sensitive material. Library opt-out
  does not redact these. A reference alone never fetches, enrolls or resolves
  by matching a title or filename. A future portable reference must use an
  explicitly authorized mapping and handle missing inputs before execution.
  No v5 history migration is required to use L1. No unreferenced library
  data goes into a Run manifest, notification, diagnostic log or crash report.

## 7. UX, compatibility and rollout

Device Sync shows four independent category rows and a peer identity.
Show Off, Awaiting peer, Initial review, Paused, Pending, Transferring,
Up to date, Needs review, Upgrade required and actionable errors. Prioritize
revocation or incompatibility over activity. Keep counts of pending objects,
conflicts and blocked items distinct. A local send ACK alone cannot show Up
to date. Require a successful two-way comparison with no outstanding edits,
repairs, unapplied pages or unresolved items. Offline show the last confirmed
state and time as diagnostics only.

Native editors surface a small review action and preserve unsaved edits when
the peer publishes. The review screen identifies type, affected item, devices,
differences and consequences for locally selected prompts. Render candidates
as inert text with exact whitespace. Never load linked resources, evaluate HTML
or dispatch tools from a diff. Show a readable error for invalid names, disk
pressure and unsupported templates. Retry only the affected item. A persistent
conflict must not flood the user with repeated notifications. Do not expose
body text or filenames in OS notifications. Localize new UI in both clients.

Deliver in independently testable phases.

1. Freeze fixtures and reconcile native data differences. Verify Kotlin and
   C# projections offline before transport. Add read-only migration checks
   with old settings, empty stores and corrupt samples. Opening settings
   cannot allocate grants, scan the entire library or mutate stock prompts.
2. Introduce private metadata, transactional publication, journal recovery
   and tool/editor integration behind an off switch. Measure main-thread
   I/O, allocation and idle work. A chat draft or sync heartbeat must never
   serialize these libraries. An unchanged reconnect transfers no bodies.
3. Allocate the negotiated transport profile, add signed cross-language
   vectors and qualify isolated paired exchange with missing chunks,
   disconnects, restart and rollback. Verify v5 history, Plans, subagents,
   attachments, Trash and authorization have independent progress.
4. Add bilateral settings and diff UI. Gate activation on the tests below.
   Rollback stops scheduling, retains private repair state and native data
   and fences unsupported writers. An older client must not modify a store
   with a pending journal. Before downgrade settle or recover publication,
   export normal data, retire affected epochs and require new enrollment.
   Never drop unresolved candidates during downgrade.

## 8. Acceptance matrix

Run each applicable case in both directions, including process restarts.
Use fake clocks, test-private roots, synthetic prompts and controlled
transports. Compare canonical revision bytes separately from local UI policy.
The [worked fixtures](sync-library-cases.json) are logical states for the
pure join. They do not substitute for actual codec or paired-device tests.

| ID | Exercise | Required observation |
| --- | --- | --- |
| L01 | Upgrade an active v5 pair with shared families | All four grants off, no library descriptors, no implicit migration of content |
| L02 | Crossed proposals, decline, delayed accept, peer replacement | Only the exact bilaterally confirmed epoch admits bytes |
| L03 | One category on, other three off, tool creates an item from a private chat | Only authorized category changes, no chat enrollment or source transcript |
| L04 | Independent equal prompts, same title, edited stock, different locale defaults | No title-based binding, no overwritten stock, choices preserved |
| L05 | Legacy wrappers, unknown variables, escaped braces, empty items, duplicate prompt slot | Stable normalized local round-trip, malformed wire rejected, no example values |
| L06 | Concurrent rename/body and description/body | Independent fields converge. No duplicate file or re-upload of unchanged body |
| L07 | Both edit same text or change two roles of one template | Two versions, no generated hybrid. Equal bytes retain both dots |
| L08 | One deletes, one renames or edits, then late stale pages arrive | Hidden recoverable full record. Confirm delete and replay cannot resurrect |
| L09 | Delete then recreate same basename, case-only rename, two-way filename swap | Identity stays correct. No overwrite or wrong-name patch |
| L10 | NFC variants, case fold, reserved stems, traversal, link substitution, malformed UTF-8 | Reject or quarantine without clobbering either file or metadata |
| L11 | Missing Active Memory, present empty, append/append, clear/patch, duplicated retry | One singleton, no repeated append, explicit conflict and causal resolution |
| L12 | Two simultaneous resolutions, stale editor Save, stale tool patch, old ACK | No silently lost changes. Stale decisions rejected and newer edits pending |
| L13 | Crash at each intent, replacement, marker, commit and ACK boundary | Resume or roll back atomically. No mixed catalog, duplicate dots or false receipt |
| L14 | Power loss, partial chunks, digest mismatch, no space, transfer over each limit | No partial publication. Retry from verified data. Other objects progress |
| L15 | Reordered or repeated states, forged scope, foreign dot, counter rollback, missing local files after ACK | Invalid input isolated. Valid replays idempotent. Explicit repair works |
| L16 | Mid-Run update with retry, tool continuation, queued send and next Run | Frozen inputs unchanged. Next capture obeys local access and explicit variables |
| L17 | Permission disabled, missing prompt, active conflict, WebUI action, tool output in shared trace | No implicit access, hidden fallback, trace rewrite or remote execution |
| L18 | Pause, offline stop, forget, re-pair, import Merge/Replace and failed restore | No stale grant revival, no archive-driven wipe or silent upload |
| L19 | Equal-byte concurrent edits then one successor, actor reversal, clock skew and long offline gaps | Same joined state in every order. No timestamp winner |
| L20 | Large synthetic library, long chat, dirty drafts and one blocked item | Bounded pages, no library work per keystroke, no chat starvation or main-thread file I/O |

Before activation record both revisions, schema and profile versions, fixture
digests, convergence checks, fault injection outcomes, transfer bytes and
peak allocation. Report untested devices and unresolved failure modes separately.
