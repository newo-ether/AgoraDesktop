# Library sync implementation and qualification

This record describes the Android and Windows implementations of the
[L1 design](sync-libraries.md). It distinguishes wire behavior from product
goals in the acceptance matrix. It applies to one paired phone and desktop.

## Compatibility and consent

* Existing pairs use conversation v5 until Android opts into library sync.
  A phone that has opted in requests a signed v6 session for this pair. A
  session with an incompatible peer fails instead of silently downgrading.
  An invitation to share a conversation authorizes no global library.
* Only native Device Sync controls can opt in. Each category has its own
  switch. Enabling a category includes future writes by authorized tools,
  including writes during private chats. The count is a local preview.
* A control slot is empty or contains a local nonce and a nullable accepted
  peer nonce. Both peers must present the matching pair of accepted nonces
  before inventory. Scope contains profile 1, roster, category and the two
  contributions in device ID order. An off control or a changed peer
  contribution retires the active agreement. Preserve local opt-in with
  one fresh pending contribution and reuse it while waiting, even after a
  restart. Never exchange inventory until both new acceptances match.
  Restores invalidate grants
  conservatively, including a merge or an interrupted import. Native copies
  remain on disk when sync stops. Pair-wide suspension stops delivery.

## Retained identity across category grants

A category switch retires the grant, not the item. Each client stores a
private, one-to-one binding between its native prompt UUID or movable file
handle and the shared random object ID. The binding is scoped to the current
pair and category. Active Memory keeps its single reserved ID. Forgetting the
pair or importing a replacement category invalidates bindings in that scope.

After both sides approve again, scan the current native copies with the
retained IDs. Start fresh clocks, staging, receipts and transfer cursors.
Never publish an old journal as the new inventory. Equal values converge
without review. Divergent versions, including offline renames, enter one
review for that ID. Resolving the review updates the existing native items.
An acceptance naming a retired contribution cannot satisfy a new proposal.

Upgrade both clients before cycling category grants. For older installations
use the current journal, or recover unique handle-to-ID pairs from retained
journal headers if sharing was already off. Never infer identity from matching
filenames, titles, contents or timestamps. Previously independent duplicates
remain separate. No wire or archive format change is required.

## Incremental exchange

The conversation round runs first. Frame 15 carries a signed envelope
binding the roster, destination, session, directional sequence and payload
digest. The Android side initiates the control exchange. Only mutually
accepted categories enter repair and transfer. Each side sends one page
per active category, phone first.

| Code | Content |
| --- | --- |
| 0 | Four control slots in prompt, skill, memory, active order |
| 9 | Scoped reoffer request for up to 16 local records with damaged or missing references |
| 1, 2, 3 | Offer key, revision, size and clock, request the header, then receive canonical state |
| 4, 5 | Request a referenced blob at a verified offset and return up to 256 KiB |
| 6 | Acknowledge the offered revision with receiver state digest, clock and conflict flag |
| 7, 8 | Defer or stop at the byte budget, and end the category page respectively |

Each direction can offer 32 dirty records and send 1 MiB of blob bytes per
category per round. Headers, control traffic and signatures cost extra.
The rotating cursor, exact-revision receipts and verified partial prefix
survive restart. Partial data is bound to key, revision and descriptor.
Unchanged references are reused. A rotating check examines file presence
and length for up to 16 records per round and hashes one record at roughly
one-minute intervals. A repair request invalidates only a matching
receipt in that epoch.

Local stamps skip redundant captures until a periodic full comparison.
Modification times never resolve conflicts. The two-actor causal register
retains concurrent versions. Native stores keep local handles, editor IDs,
permissions and model choices. The private journal records base value,
receipt, state and publication phase per item. A persisted publication
intent can resume if the native value still matches the base or target.
Conflicting records require a review decision. Local disappearance or
clearing an existing Active Memory requires confirmation before propagation.

## Request projection and conversation identity

Both native clients inject ordered skill and saved-memory catalogs with
the same escaping and line-break rules. Prompt role items are structural.
Tool definitions, local sandbox access, prompt choices and branch
selection stay local. Provider cache reuse is outside this protocol.
Do not alter permissions or rewrite a trace to induce a cache hit.

For a detached conversation with known prior root identity, a new explicit
share derives a common identity from the new pair and previous root.
This also covers simultaneous re-enrollment. The receiver must authorize
sharing its detached local changes. Titles and message content are never
used to deduplicate unrelated chats. Existing clones with no retained
identity are not merged automatically.

## Evidence and open qualification

Use `development/verify-peer-sync.ps1` with both checkouts to run the isolated
TLS, Room and SQLite scenario. It exercises bilateral consent, native
projection, large transfers, repair, rename versus body edits, relinking,
graph replay, restart, media and recovery. Kotlin and C# replica tests
also check both join orders, conflict resolution, restart and retirement.
The duplication scenario is synthetic. No user chat was used to test it.

The following remain open against the full design.

* Review supports selecting a version and renaming. It lacks a dual-device
  workflow to link independently created IDs as one, a field-level merge
  editor and a separate detached-conflict browser after forgetting.
* Native writes are observed at sync time. The per-record intent does not
  make independent storage owners one transaction. Power loss at every
  filesystem boundary and stale editor saves need additional testing.
* Filename validation uses platform Unicode support. Exhaustive Unicode
  15.1 folding parity, allocation ceilings and all storage fault cases
  remain unqualified. A category with no pending conflicts can still be
  transferring. The UI does not certify a fully current two-way snapshot.
* Real library sharing is opt-in. Tests use private synthetic stores and
  never enable grants on an installed device.
