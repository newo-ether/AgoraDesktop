# Two-device conversation sync prototype

This is the first user-testable slice of the [implementation plan](sync-implementation-plan.md).
It extends S6 with selected S7–S8 features. It does not qualify those phases
for a production release. The [product contract](crdt-sync.md) and
[transport profile](e2e-transport.md) remain the targets for later phases.

## Trying the prototype

1. Open Settings → Device Sync on Windows or Linux. Select Tailcat or the
   local IP and optional port, then check the phone target before choosing
   Pair Device. TCP defaults to 39453. The UI can display a separate
   one-time owner recovery credential. Keep it offline and private. It does
   not contain chats. This prototype has no recovery import screen.
2. Open Device Sync on Android. Scan the invitation QR or paste the
   v1, v2 or v3 invitation, check the displayed address and connect.
   Compare every group on both screens before confirming on Desktop. A new
   invitation is required after cancellation, failure or the two-minute timeout.
   If confirmation was interrupted after Windows saved membership, forget
   that pairing before starting again.
3. Devices lists this computer and the paired phone. Match the desktop address
   and the short Android device ID across the two screens. Use the switch on
   the other device's row to pause or resume. Forgetting still needs confirmation.
   Under Conversations, turn on a settled chat to share it immediately.
   All its branches, including tool history and eligible files, are
   shared with the paired device. Existing active shares automatically include
   the entire tree on the same root when both peers update. Paused links wait
   for resume. Stopped shares and forgotten pairings stay retired.
   Other conversations stay local. Use non-sensitive fixtures for evaluation.
4. Disconnect one peer, continue on both, and reconnect. Inspect both replies
   through the ordinary branch controls. Each device keeps its selection.
   Continue on either device without granting access again. The conversation
   list in Device Sync and the navigation drawer show per-chat delivery state.
   Scroll to the end of the list to refresh it. The lists render visible rows
   on demand and preserve the reader's position across status changes.
   A received transcript cannot start a model, tool, task or agent. Select
   a local model separately when needed for a new request.
5. Pause to keep a pairing without transferring. Stop sharing a chat to
   retire that local grant. Forget a device to retire all local grants for
   the pair. Neither operation recalls data already sent. Forget on both
   sides before enrolling a replacement. Firewall configuration is left to
   the operator. A changed listener address requires a new pairing.

## New chats and delivery

**Device Sync → Preferences → Sync New Chats** is off by default on each
installation. It applies only to ordinary chats created here, including
the local WebUI. It never enrolls earlier chats, Tasks, imports or forks.
The New Chat menu shows the sync choice and lets you override it for this
draft. The welcome area stays free of device labels. Once you start typing,
changing the default leaves the draft alone. Only the first accepted send
records a shared root. A failed
admission leaves the draft in place. No draft content goes to the peer.

An offline device retains its choices. A deliberate pause makes fresh chats
local. A pending shared draft needs review after a pause or replacement
pairing. Switch it to local and, if desired, select the current peer again.
The automatic preference applies again to fresh chats when resumed.

Right-click a chat in the Windows drawer or long-press on Android to change
sharing. Open **Sync Details** for delivery state, the last confirmation
seen in this session and available failure information. **Retry** requests
another attempt. On Windows this waits for the next phone connection.
A receipt applies to a committed version. Later writes require a new receipt.
When generation is active the receiver defers new content before requesting
the tree or its files. The sender retries without recording a receipt.
Check sharing on the other device if it refuses the grant. An application
failure after transfer leaves the affected chat pending for reconciliation.

## Managing a shared conversation

Update both installations together. Existing pairings stay valid. A peer using
the older session format cannot exchange chats with the updated application.

- **Pause Sync** keeps local history and edits. Resume to reconcile them.
  The existing **Sync Chat** switches in the chat menu and Settings share
  once, then pause or resume locally. A device pause leaves these switches
  unchanged. Paused chats retain their details and shared deletion prompts.
- The separate drawer **Stop Sync** action retires the grant, preserves both
  copies and keeps the full-history identity mapping while the local chat
  survives. Only explicit local sharing can reconnect a stopped chat on the
  same pair. Never match by title, content or an archive's local ID.
  For a same-pair renewal the 64 lowercase hex digits are `a607a001`, then
  the first 48 digits of SHA-256 over UTF-8 `agora/1/relink/{pair}/{oldRoot}`,
  then an eight-digit hex counter starting at 1. Later renewals keep the
  first 56 digits and increment the counter. Both endpoints can re-share
  independently or skip offline renewals. Only an active full grant can
  adopt a matching later renewal in its graph transaction. A paused or
  stopped peer rejects it until locally enabled. Earlier grants stay closed.
  Re-pairing under a different pair keeps the original full digest rule.
  Update both endpoints together. Previously discarded associations and
  already duplicated conversations are not reconstructed.
- **Save a Local Copy** creates an independent local conversation with fresh
  IDs. Its managed attachment references survive deletion of the original.
- **Remove from This Device** is local and works offline. Unsent changes can be lost.
  It releases the local history and keeps the exclusion across restarts. Choose
  **Reopen on This Device** to request the history from the peer again.
- **Move to Trash** in the native Drawer or chat menu names the affected
  devices before confirmation. A disconnected peer sees the deletion when it
  next exchanges changes. The 30 days start at the original deletion time.
  Expiry is processed when sync or management next reads the retained records.
  A device checks both that deadline and 30 days of locally measured time.
  A late delivery, reboot or clock change can delay cleanup until the peer
  confirms permanent deletion or both checks pass. Restore remains available
  during this hold. The local timer never travels over the wire.
  Active work, drafts, queued work and linked local agents can defer removal.
  The existing local cleanup and stop-sharing actions do not issue a shared
  deletion.
- **Empty Trash** permanently removes the confirmed set on both devices.
  Offline peers apply this on reconnect. Deletion records remain hidden to
  prevent replay. **Forget Device** only empties local Trash for this pairing.
  It keeps normal conversations and recovered work on this device.
- **Restore as New Chat** creates a fresh shared identity. The original stays
  in Trash until its deadline or a separately confirmed permanent deletion.
  **Recovered Changes** lets the user inspect and save unseen offline work
  locally. A late edit cannot restore a deleted root. A deleted branch hides
  its descendants while unrelated siblings remain valid. Removing the last
  visible branch does not issue a root deletion.
- Each title and pin has a separate two-device version vector. Manual titles
  outrank generated titles. Concurrent manual edits choose the ordinal minimum
  and expose the alternate title for explicit resolution. Concurrent unpin wins.
  Branch selection and scroll position remain local.

## Supported scope and limits

- One Windows administrator and one Android member. No account, official
  endpoint, mailbox, push, auto-discovery, network scanning or Dispatch.
  Android initiates exchanges. Keep both processes awake and reachable.
  A healthy exchange waits seven seconds before the next one. Failures back
  off up to about thirty seconds. This is a foreground prototype without an
  Android background delivery guarantee.
- Windows uses user-scoped DPAPI. Android uses no-backup storage with a key
  protected by Android Keystore. The profile contains the device keys and
  roster. The recovery credential is excluded. This profile uses exportable
  encrypted TLS key material. Hardware-backed non-exportable TLS key support,
  key renewal and independent security review remain open.
- Use Windows with TLS 1.3 and Android API 29 or newer. Android requires
  [SSLParameters.setApplicationProtocols](https://developer.android.com/reference/javax/net/ssl/SSLParameters)
  and checks [SSLSocket.getApplicationProtocol](https://developer.android.com/reference/javax/net/ssl/SSLSocket).
  Pairing and history use different ALPN values and fresh connections. History
  requires both pinned certificates, matching roster IDs and fresh signed
  session proofs. A missing ALPN result is a hard failure.
- A pair can have more than 128 active roots. Each shared tree allows 4,096
  terminal runs, 8,192 messages and 160 MiB of UTF-8 text, detail and Plan data. Titles
  and model labels each allow 4,096 UTF-8 bytes. Android additionally checks
  the materialized row size and the persisted segment budget.
- The full profile carries settled messages, tool calls and results, portable
  thought segments and compact history. It supports up to 1,024 unique managed
  files per root, 128 MiB per file and 512 MiB in total. It automatically
  transfers eligible files after consent. An external URI cannot authorize
  reading an arbitrary file. When a managed file with a known digest is
  missing, its transfer remains pending while later messages can still sync.
  An unresolved reference without a digest can block export. Separate
  subagent conversations, automation ownership and active workers remain local.
  New shares and edits preserve tool arguments and results, including paths
  or secrets embedded in the text. Runtime logs, independent credentials and
  request headers stay local. Previously filtered publications retain their
  identity. A surviving original can enrich them only when its legacy
  projection matches the committed version exactly. Both commitments survive
  branch deletion so delayed copies cannot resurrect or fork the old message.
- Existing branch selection,
  credentials, drafts, prompts, attachment paths, provider continuation data, model
  configuration and execution state stay local. All selected text, including
  sensitive material pasted into messages, is shared with the approved peer.
- With full history,
  editing a published generation gives it and its dependents fresh portable
  identities. The peer keeps the old branch alongside the revision.
  Removed branches and their late descendants stay hidden on replay.
  Other branches can continue syncing.

## Two-device CRDT exchange

The signed session transcript uses hello version 5. The generation manifest includes the [family records](sync-conversation-family.md). A different version
stops the session before either side can exchange or apply changes. Both
devices must update. The existing enrollment stays valid. Each side exchanges
lifecycle records before either history stream, Android first. Within the
authenticated channel frame 11 requests a page of explicitly reopened roots.
Frame 12 carries a signed record of kind 8 binding roster, root and SHA-256
of the attached UTF-8 state. Two null fields end the page. Frame 13 returns
a signed receipt of kind 9 binding the roster, original sender and accepted
record hashes. A page contains at most 128 distinct roots and 4,000,000
state bytes, with a 1,000,000-byte limit per root. Received states merge
transactionally. Only accepted states get receipts. Receipt caches may be
lost on restart. A new root requires a committed history before its active
metadata can be acknowledged. Deletion evidence can arrive before history.

The two-member roster hash identifies the pair. The current implementation
uses direct exchange with a signed generation inventory per changed root.
Each side signs its own two-reader scope assertion for that root. There is
no scope change, ancestry reconciliation or forwarding in this profile.
These assertions cannot be used as a multi-device grant chain. The Android
sender goes first. A roster inventory with the agreed head ends each batch.

Each direction sends one page of at most 128 distinct pending roots per
authenticated connection. Order roots by unsigned ID, starting strictly
after the last attempt and wrapping at the end. Advance before reading the
snapshot so an unavailable file or a connection cut cannot indefinitely
starve later roots. Refresh the pending set on the next exchange. Omitted
roots are still pending and no receipt is inferred from a page boundary.
Receiver limits and framing remain unchanged. A peer with the earlier
128-grant storage limit can reject an extra root without acknowledging it.

The cursor is local to a worker and can be lost safely. A restart checks
all grants again. Cache only one received digest per active grant plus
the current page, prune retired roots between exchanges and recheck the
individual binding before acknowledging a cached digest or serving data.

Each root advertises a scope object ID and an edit object ID. The receiver
requests both or returns a cached applied receipt for an unchanged digest
still bound to the pair. When local export detects a missing managed file,
discard that root's cached receipt even if the peer's edit ID has not changed.
The next identical offer can then supply the lost bytes. The sender rechecks
the grant before transfer.
The receiver checks both signatures, object IDs, owner, signer, audience,
root, format and graph. State 1 is returned after a successful store commit
or verified duplicate. A rejected root remains pending. A new transport
session can repeat the exchange without replaying any user action.

### Immutable changes

The journal consists of committed native runs and messages, portable identity
commitments, structured details and retained removal facts. The durable
frontier is the set of present facts, never the maximum observed counter.
A restart can reconstruct that set and re-advertise it without a second copy
of the chat database. The delivery cursor and cached acknowledgments are
disposable. Every local revision changes its own record digest. A different
message under a sealed identity fails validation except for verified legacy
enrichment. A real edit creates a new generation identity.

Replaying a replaced generation alone leaves it hidden on the editor's
device. A new reply to the original generation restores only the needed
ancestors through both run and message links. Their verified portable IDs
are rebound to fresh local rows in the same transaction. Explicit removals
and their descendants remain excluded even when a late reply names them.

The signed kind 3 record commits to the format 5 inventory by length and
digest. Each immutable record consists of a run and its messages sorted by
portable ID. The exact body and structured detail bytes participate in its
digest. The inventory lists these records by portable run ID. File entries
are ordered by digest. Zero in the encoded length field means that an old
missing file has no known length. Otherwise the field is the byte count plus
one, including for empty files.

```cddl
inventory = [5, root: id, title: tstr, changes: [1*4096 [id, uint]],
             media: [*1024 [id, uint, bool]],
             members: [*256 [id, id / null, tstr, [*4096 id], bstr]],
             snapshots: [*8192 [id, bstr]]]
change = [run, [*8192 detailed-message]]
request = [14, signed-edit-id: id, [1*128 id]]
```

Request only missing digests from the authorized offer, once each. Frame 10
carries contiguous chunks keyed by the requested digest. Recheck access for
each chunk. Reuse exact local records under the same root. A bounded private
inbox stages incomplete pages for one transfer per pair. Retain only a
verified prefix after interruption and require a fresh signed offer on resume.
Reassemble and validate both dependency graphs before committing the join.
Arrival order does not select a branch. The receiver may commit a complete
history before the files arrive. Missing content never satisfies a file
request. A subsequent offer can repair file bindings without rewriting the
conversation or creating another generation. Failure 9/3 keeps the item
pending for repair. A full receipt requires all offered files.

Title and pin are independent multi-value registers. Keep non-dominated
candidate writes with their original two-device clocks. The projected clock
is only used to create later writes. An automatic title cannot retire a
manual candidate. Among concurrent manual names choose the ordinal minimum
and retain the alternative. Concurrent unpin wins. A later user action
observing the alternatives resolves them. A legacy aggregate without
candidates is one compacted event.

### Row encoding

Format 1 in the historical profile uses deterministic CBOR arrays. Identifiers
are 32-byte strings. Rows sort by unsigned ID bytes. Text bodies are strict
UTF-8 byte strings. Times are epoch milliseconds. Integers use the shortest
unsigned representation.

```cddl
snapshot = [1, root: id, title: tstr, runs: [1*256 run], messages: [1*512 message]]
id = bstr .size 32
run = [id, parent: id / null, status: 2..4, started: uint, ended: uint]
message = [id, parent: id / null, run-id: id, sequence: uint, role: 0..2,
           status: 4..6, time: uint, body: bstr, model: tstr / null]
```

Run status values in order are completed, stopped and failed. Message
roles are user, model and error. Message statuses are success, stopped and
error. Run and message parent graphs are checked independently. The database
maps wire IDs to fresh local IDs and persists commitments to immutable fields.

## Materialization and ongoing delivery

The local graph validator joins Run objects directly without serializing the full tree.
A full tree uses the format 1 row layout with a
nullable UTF-8 detail byte string appended to each message, a leading
version 2 and a final ordered list of file digest and size pairs. Details
use allowlisted JSON with portable message links and media references
of the form `agora-media:<sha256>`. Managed storage paths stay inside the local
adapter. Paths written into arguments, results or other trace text are literal
content and survive unchanged, as required by the
[native trace invariant](crdt-sync.md#native-agent-trace-invariant).
Rows sort by portable ID and files by digest. A Run and the manifest each
have a 16 MiB ceiling. The combined encoded Run budget is 164 MiB including
framing. Requests target 4 MiB per page, allowing one larger Run alone.
Individual transport frames have a 1 MiB maximum and chunks carry up to 256 KiB.

Each pair keeps replaceable per-root sent and received indexes in private
staging. Each binds an authenticated edit ID to local revision stamps and
wire digests and lengths. All exact message and Run fields participate.
Confirm sent data only after verifying the signed receipt. Confirm received
data only after the join and successful media handling. A matching received
edit can skip a repeated join after restart only when the authorized live
manifest matches byte for byte and no files are missing. Damaged or absent
checkpoints cause recomputation. They never suppress a fresh request or
replace local facts, removal barriers or authorization. No wall-clock
cutoff or cached conversation body is needed.

### Unchanged conversations after process restart

Room 60 and Desktop SQLite 11 add an initially empty, local `sync_proofs` table.
No pairing change, new frame or feature negotiation is required. Every session
still authenticates, exchanges lifecycle changes, checks the live grant and
generation state, and verifies fresh signed receipts per root. A hit sends
the two ordinary inventory headers. No message rows, Run index or manifest
body are needed on either side when both peers recognize those headers.

Each Desktop generation check must address just the granted owner. Resolve
the pair and root and test the owner's live slot in the same read transaction.
Do this afresh before using a proof or acknowledging a repeated incoming edit,
and when explaining an unavailable export. Skip busy roots before sending
an offer or projecting the conversation. Continue the page for other roots.
Never materialize a global set of running owners once per root.
A missing owner can still receive a first offer
under the existing independent authorization checks.

A proof binds one roster and root to both signed scope and edit identifiers.
The v1 checksum covers this identity and the four identifiers. Change its
version when projection semantics change. Only full, file-free conversations
qualify. An empty wire member list is normal for one owner with no Plan.
The owner must have a durable membership row. Android verifies its sent
receipt and the peer's identical manifest against a fresh local echo.
Desktop verifies the incoming offer and matches its digest against the
acknowledged local export. Each adapter arms a random token before the
decisive local projection and can publish only while that token survives.
Native conversation, message, Run, membership, content binding and grant
writes invalidate the affected family in the same transaction. Rollback
restores the prior token. No timestamp, message count or UI state proves
equality.

Missing, damaged, obsolete and invalidated proofs take the existing Run
path. Files always retain the normal availability and repair checks.
A peer that requests data still gets the usual signed records, manifest and
requested Runs after re-projection. If the offered identity changed while
waiting, abort that exchange and retry from current state. Never grant access
from a cached identifier or replace local history with a cache entry.

The desktop store may reuse immutable per-Run projections in a bounded
process-local cache. Connection-private SQLite tickets are invalidated by
native and mapping writes in the same transaction. Another connection's
commit invalidates the cache. Recheck ownership, graph shape, file bytes,
current plans and grants before offering a manifest. External tool links
require ordinary projection. On a proof miss after restart, rebuild from native rows.
Reusing a projection never supplies a receipt, changes permission or prevents
the peer from requesting a Run again.

This two-party prototype uses direct requests on the authenticated session.
A receiver can request each declared file once per offer. Each signed file
index binds the edit, a random transfer ID, digest, size and ordered hashes
of 256 KiB chunks. The receiver verifies its partial file against the new
index and truncates at the first incomplete or mismatched chunk. Both peers
check positions and chunk hashes. The receiver checks the final length and
SHA-256 before the store can adopt the bytes. A partial file belongs to the
pair's private staging area. A different incoming tree can evict unrelated
partial files. The store copies into locally chosen managed paths and reuses
verified duplicates. An applied receipt covers the whole committed tree.
The prototype does not implement a relay or a general multi-device attachment index.

For display media referenced by Markdown in shared model answers, negotiate
`agora-peer/1+media` on an existing pair, with legacy `agora-peer/1` fallback.
After the ordinary exchanges Android asks first, then Windows. Each direction
allows up to eight requests and ends with `[32]`. A request is
`[30, root, message, kind, slot]`. The slot hashes UTF-8 kind, ordinal and
link separated by LF. Normalize angle brackets, spaces encoded as %20 and
backslashes. Pictures use the zero-based picture ordinal. Posters and videos
use zero. Kinds 1, 2 and 3 have limits of 20, 2 and 128 MiB respectively.
Respond with `[31]` for unavailable content or `[31, signed]` with a signed
record of 31, request hash, content hash and length. The signed record hash
binds the ordinary chunk protocol to this request. Finish with `[32, hash]`
after transfer or a verified local hit.

For a user video missing from a shared Android message, Windows requests
kind 3 with the attachment metadata index and literal link `user-video`.
Only the original Android sender can serve a matching sandbox video from
that user message. Use the same grant, file transfer and local receipt
checks. Never pass a device path or change the message for playback.

For answer media, check the current full grant and exact model message before serving. Validate
the slot against that answer. Only locally admitted display copies are eligible.
No paths travel in requests. No tool or network fetch occurs on behalf of a
request. Received display receipts stay local and do not dirty history.

A local change invalidates the affected delivery watermark. Android watches
the Room change counter and the grant, coalesces writes and wakes its
exchange loop. Windows listens for committed store changes. Both sides
retry pending work, periodically recheck confirmed roots and rebuild delivery
state after restart. A receipt for a prior snapshot cannot clear a newer
change. The UI distinguishes waiting, paused, pending, transferring,
blocked and confirmed. Confirmation refers to the last
accepted snapshot. It cannot recall copies or guarantee remote retention.

## Verification and rollback

### Repeatable cold reopen lab

From AgoraDesktop run `./development/bench-peer-reopen.ps1 -AndroidRoot ../Agora -Samples 3`.
Use an idle loopback lab with JDK 21. The script creates private synthetic profiles,
pairs over TLS and by default transfers 12 independent one-Run conversations with 256 KiB
answers, then completes a bilateral settling round. Each step waits for the
previous Android JVM worker and .NET test process to exit. Reopen the same
native SQLite state, profile and checkpoints. Only isolated test workers
exit. Real apps, profiles and chats stay untouched.

Measure Android-side wall time from loading the saved profile and opening
Room through the final inventory terminator. Desktop starts listening first.
Its open time is reported separately. Exclude test framework launch, UI,
physical network latency and notifications. Count protocol bytes in both
directions above TLS, outbound frames and Android projection calls. The
last step edits one conversation offline. Require delivery of its new answer
and exactly one distinct projected root. All other roots retain their proofs.

| Cold lab on Windows, three samples | Previous | With proofs |
| --- | --- | --- |
| History exchange, ms | 435, 438, 451 | 126, 120, 121 |
| Total, ms | 1171, 1205, 1276 | 911, 868, 838 |
| Android projections per round | 24 | 0 |
| Android frames per round | 102 | 54 |
| Protocol bytes per round | 40,186 | 22,066 |

These are sample observations, never latency thresholds. The previous
measurement ran the same workload before integrating proofs. Assert the
work avoided and actual delivery independently of timing.

### History size and serial receipt cost

Run in PowerShell from the Desktop checkout with an idle loopback interface.
The opt-in test uses only synthetic data. It requires no Android checkout.

```powershell
$previous = $env:AGORA_RUN_SCALE
try {
    $env:AGORA_RUN_SCALE = '1'
    dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release `
        --filter 'FullyQualifiedName~SyncRunScaleTests|FullyQualifiedName~SyncRunProbeTests' `
        --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE) { throw 'Sync Run benchmark failed' }
} finally {
    $env:AGORA_RUN_SCALE = $previous
}
```

[SyncRunScaleTests](../Agora.Runtime.Tests/Sync/SyncRunScaleTests.cs) fixes
the page at 128 conversations with 1, 100 or 1,000 completed Runs and one
message per Run. [PeerPageLab](../Agora.Runtime.Tests/Sync/PeerPageLab.cs)
seeds a private SQLite store via `ApplySync`, copies it while closed and
settles both peers before timing. Each variant gets one warmup. Record
three samples per variant and report their median in milliseconds. Alternate
the order of old and new checks for the file and protocol measurements.

- **SQL** runs 128 prepared probes in memory using the fixture's real table
  definitions and rows. Compare `DISTINCT` with the live-slot `EXISTS`.
  Inspect the printed plan. Both use the same covering index. The old query
  scans it for every root. The new search binds both `conversation_id` and `active_slot`.
- **Store** makes 128 file-backed checks including current grant resolution.
  The old callback materializes the set of generating conversations each time.
  The new callback resolves the owner and probes its slot in one read transaction.
- **Page** times both directions of the production `PeerProtocol` over loopback
  TCP with new inventories and open SQLite stores. Only the measured Desktop
  callback changes. Its .NET counterpart always uses the point lookup. Each
  page requires 256 Desktop checks, 256 signed receipts and zero projections
  or applies across both peers. This isolates the callback change. Pairing,
  process startup, TLS, lifecycle and Android are outside this timer.

Windows, .NET 10.0.16, SQLite 3.53.3. Each cell shows old → new.

| Completed Runs | SQL, ms | Store, ms | Page, ms |
| ---: | ---: | ---: | ---: |
| 128 | 0.314 → 0.198 | 2.582 → 1.891 | 119.209 → 124.312 |
| 12,800 | 22.049 → 0.095 | 25.145 → 1.814 | 166.575 → 112.084 |
| 128,000 | 228.424 → 0.101 | 629.720 → 2.297 | 1477.778 → 125.468 |

The receipt experiment uses one completed Run per root. It adds a single
wait before each signed ACK body on a proof hit, in both directions. It
does not delay other frames. The sender waits for each response. With N
roots in each direction the added cost is approximately 2 × N × RTT.
The table gives three-sample medians. Parentheses show the measured sum of
waits per page. Windows timer scheduling can overshoot each requested delay.

| Roots | ACKs | No delay, ms | +10 ms per ACK, ms | +30 ms per ACK, ms |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 2 | 1.09 | 29.61 (27.79) | 90.77 (88.31) |
| 16 | 32 | 15.25 | 499.36 (475.31) | 1174.37 (1146.62) |
| 128 | 256 | 109.49 | 3980.72 (3782.31) | 9239.33 (9015.14) |

For 128 roots, exact 10 or 30 ms RTT would add 2.56 or 7.68 seconds
respectively. This models serial waiting only. There is no real phone,
radio, traffic shaping, packet loss, congestion or protocol change in this test.

### Paired 128-root comparison

Run `./development/bench-peer-reopen.ps1 -AndroidRoot ../Agora -Roots 128 -Samples 3`
with Android at `1de90732a` and JDK 21. For the previous build, extract
`git archive 3a34212` into a separate directory and copy only the updated
`development/bench-peer-reopen.ps1` and `Agora.Runtime.Tests/Sync/ReopenBenchTests.cs`
there to support the same root count. Pass the same absolute Android checkout
path to both runs. Run sequentially since the listeners share a port.

This is the cold reopen lab above, with one Run and a 256 KiB answer per
conversation. Both fresh processes use the production TLS exchange.
Android runs under Robolectric. Timings exclude launching the test workers
and opening the Desktop listener. Each column is an independent median.

| Desktop | Desktop open, ms | Android open, ms | TLS, ms | Lifecycle, ms | Chats, ms | Android total, ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 3a34212 | 93 | 406 | 214 | 408 | 547 | 1594 |
| e0c6fe1 | 94 | 416 | 213 | 381 | 561 | 1553 |

All six measured rounds returned `Synced`, with 128 receipts in each
direction, zero Android projections and applies, 518 Android outbound
frames and 225,880 protocol bytes. One offline Desktop edit then required
exactly one distinct projected root and one Android apply. Android verified
the new answer and Desktop verified that the other 127 proofs survived.
The 128,000-Run fixture is specific to the SQL, store and .NET page tests.
In the small paired fixture, chat times overlap (539–571 ms before and
508–576 ms after). Three rounds do not establish a small-history speedup.
The history-size sweep isolates the effect of the live-slot lookup.

### Paired protocol regression

On a Windows development host with restored dependencies and Android JDK 21,
run [the paired test](verify-peer-sync.ps1) from the desktop checkout with
`./development/verify-peer-sync.ps1 -AndroidRoot ../Agora`. The test uses
loopback only, the actual Windows service and SQLite, Android production
transport and Room under Robolectric. The JDK TLS provider supplies ALPN in
the JVM test. The desktop Conscrypt build bundled with Robolectric returned
no negotiated application protocol during preflight. This test does not
exercise a physical Android TLS provider or a camera.

The test performs manual-code comparison using isolated files, grants the
pair, shares a chat, disconnects, appends matching inputs under the same
answer, reopens the databases or services, checks the shared digest and
local selection, replays history and shares a second root in reverse. It also
checks tool history, bidirectional file transfer, a damaged partial file,
full sharing by default and a new turn after delivery. It exercises rename,
eviction, reopen, an offline edit racing Trash, restoration and purge before
forgetting the peer. No model credentials or production profiles are used.

SQLite advances to schema 7 with a pre-migration backup and Room advances to
56. Existing Trash entries start their local timer at first observation.
Pause sync first if a problem occurs. Preserve the upgraded stores and
repair forward. Older applications may reject the upgraded schemas. Do not
overwrite current data with a pre-migration backup.

## Pairing and address updates

Conch and Filo use separate scan parsers. A scan only fills the add-device
draft. Conch uses `agora-conch-v1.<kind>.<endpoint>.<port>.<key>.<label>.<expiry>`.
Binary IP, UTF-8 key and label use unpadded canonical base64url. Kind `ip` uses a
decimal port. Kind `tc` uses the opaque address and port marker 0. QR display
lasts at most 60 seconds. Check the signed-in device, address and key before
saving. Neither hiding nor expiry revokes long-lived credentials. Filo IP v1
has no expiry. Preserve its JSON management reply and Tailcat v2 format.

The sync listener accepts one local IP literal with optional port. The
advertised target can instead specify another reachable IP or DNS name and
port. Wrap IPv6 in brackets when entering it. The v3 invitation carries a raw
host and integer port, signed through the existing enrollment transcript.
IPv4 on port 39453 keeps v1, Tailcat keeps v2 and virtual port 39453.
No HTTP, proxy, path or WebSocket parsing is involved.

A paired device can change transport without another enrollment. Desktop
signs an `agora-route-v1.` record with the existing owner, device, roster,
random ticket, 120-second deadline and target. The other device authenticates
this record before dialing. A changed bind opens a temporary verification-only
listener. Same-bind changes use the existing one. Both negotiate
`agora-route/1` with TLS 1.3, mutual pins and signed challenge responses.
Manual IP/domain verification omits the ticket and can only reach an existing
listener. A ticket must match the active offer and listener. Check the original
pair again before committing. Android stages the protected profile before
acceptance and finishes after a signed receipt. Desktop replaces its protected
profile atomically and rolls back a failed receipt write. No new grants, roster,
chat changes, automatic failover or permanent second listener are permitted.
If the final response is lost after a successful write, issue a fresh route
code from the same paired desktop. Neither enrollment nor access reset is needed.

Run the isolated `verify-peer-sync.ps1` lab from Desktop with the Android root.
The default loopback lab substitutes the tunnel bridge only. Verify relay and
direct connectivity separately on authorized test devices.
