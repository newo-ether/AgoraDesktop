# Android and desktop sync implementation plan

Status on 2026-12-17 — development on `feature/cross-device-sync` in both
repositories. No client feature is enabled by this plan. [Product behavior](crdt-sync.md)
owns the decisions and I01–I13. [Transport v1](e2e-transport.md), its schema and
vectors own the security boundary. Resolve disagreements there before changing a
client. This plan owns delivery order, integration points and exit evidence.

The [two-device text prototype](sync-text-prototype.md) documents the first
integrated S6 demonstration, wire subset, limits and reproducible checks.

## 1. Branches and reproducible integration

- Branch points are AgoraDesktop `a3dfca6` and Agora Android `17abae94`.
  Keep each master available for unrelated releases. Review incoming changes to
  message identity, deletion, migrations and admission before merging master into
  each feature branch. Repeat both suites after integration. Never rewrite shared
  history to align the repositories.
- Desktop development owns versioned contracts and synthetic fixtures. Android
  vendors the identical fixture bytes in test resources. Each build runs alone.
  Before accepting a pair, compare fixture SHA-256, run both suites and record
  the two commit IDs, schema versions, protocol profiles, fixture digest and
  evidence together. A branch name alone cannot establish compatibility.
- Land the contract and expected outcomes first, then independent implementations,
  then paired evidence. A protocol change needs positive, rejected and old-peer
  cases. Unknown required formats stay pending or unsupported without an applied
  receipt. Keep a compatible, disabled pair available before merging either
  feature into master. Publication is separate.
- Keep Conch, Filo, remote sessions and the existing WebUI server independent.
  No new hosted dependency. Build a standalone optional mailbox under a separate
  target only when the asynchronous route is ready. No third repo is required.

## 2. First demonstration and work ownership

On synthetic history create a common answer. Disconnect. Create independent
identical sends and multiple candidates. Delete the last visible branch on one
peer. Exchange duplicate and out-of-order histories. Verify the same surviving
parent edges, isolated equivocation and retained hidden data. Repeat with a whole
root deletion. No worker, credential, database or network should be necessary
to compute that projection. Later repeat the scenario through two real local
stores and an authenticated link with execution counters attached.

With both projects restored and the Android JDK selected, run
`./development/verify-sync-graph.ps1 -AndroidRoot ../Agora` from Desktop.
The [paired check](verify-sync-graph.ps1) compares fixture bytes, runs the
focused tests and prints the revision pair. Record a clean pair for sign-off.
The fixture encodes nodes as [ID, parent ID or null, body]. Expand numeric
aliases to 64 lowercase hexadecimal digits and hash each UTF-8 body with
SHA-256. Visible and hidden nodes preserve those exact parent and payload
bindings. Pending and quarantined IDs never enter either view. This notation
is only for offline tests and cannot be sent over the wire.

| Owner | First integration point | Boundary |
| --- | --- | --- |
| Shared contract | Desktop development and Android development registry | Canonical bytes, rejection cases, threat decisions and fixture release |
| Pure merge | Agora.Runtime and Android core:model | Deterministic history, no storage or runtime entry point |
| Persistence | Agora.Storage SQLite and Android data:database Room | Existing graph stays authoritative. Sparse identities, barriers, inbox, outbox and receipts share its transactions |
| Connectivity | Separate desktop sync adapter and Android app adapter | Key storage, framing, discovery, scheduling and quotas. No generation dependency |
| Presentation | Desktop shell, Android Compose, shared WebUI source | Existing chat list, branch selection and settings. Keep generated web assets aligned |
| Execution | Desktop RuntimeHost and Android ConversationCommandMailbox | One target-local admission path. No provider calls inside sync apply |
| Verification | Independent per-repo tests and paired harness | Synthetic users, fake clocks and providers, temporary databases and captured destinations |

## 3. Delivery dependencies

Each row is a testable checkpoint. Independent rows can proceed together. Gates
refer to verified outcomes, not merely to the presence of a project or a screen.

| ID | Requires | Result and exit evidence |
| --- | --- | --- |
| S0 | — | Baseline both checkouts, replay public vectors with reference implementations, isolate build and test data |
| S1 | S0 | Pure history merge in Kotlin and C#. Same fixture outcomes under reordering, duplication, partition and reconciliation |
| S2 | S1 | Format 1 schema, canonical encoders and decoders, immutable graph and field semantics, differential fixture runner |
| S3 | S0 | Platform key and transport proof. Both clients verify published vectors, reject tampering and authenticate each other in both directions |
| S4 | S2 | Additive persistence and local change capture. Kill and restart around every commit and receipt boundary |
| S5 | S3 | Pairing, enrollment, revocation and conflicting authority. No user content needed for this gate |
| S6 | S4, S5 | Two real stores sync text on LAN with cut links, restarts and blocked vendor endpoints. No external calls on apply |
| S7 | S6 | User-facing scope, metadata, Trash, branch recovery and honest status. Existing chats stay local until explicitly shared |
| S8 | S6 | Verified media and independent Fork, interrupted transfers, safe garbage collection, portable context and linked agent history |
| S9 | S7, S8 | Three-peer replication, background scheduling and optional encrypted mailbox with actual user-operated deployment tests |
| S10 | S7, S8 | Separate encrypted recovery archive. Restore after total device loss, without reactivating grants, commands or jobs |
| S11 | S7, S8 | Direct Dispatch L1, then L2, then L3. Every step has its own permission, crash and duplication tests |
| S12 | S9, S10, S11 | Paired release candidate, independent security review, failure drills, compatibility and rollback rehearsal |

S1 and S3 can start independently. S6 is the first live demonstration. S11
must work when the mailbox is absent. S9 cannot enable offline Dispatch.
Keep sync, mailbox, recovery and Dispatch separately disabled until each has
passed its gates. A test build may exercise an isolated incomplete path.

## 4. Implementation sequence

### S0–S2 · Define what converges

1. Freeze the existing public [transport vectors](e2e-vectors.json) as inert
   format 0. Reference Python and Go checks cover sample bytes and failures.
   Add the same tests in the clients. Keep synthetic keys outside real stores.
2. Start with [graph fixtures](sync-graph-v1.json). S1 projects one authorized
   root from immutable message facts, branch barriers and a root barrier.
   Keep the union of facts across merges. The projection is disposable.
   Bind each message to its real parent and payload digest. Reject cross-root
   merges. Stage missing parents, isolate cycles and contradictory identities
   with their descendants. Retain hidden facts for later recovery decisions.
   Never infer deletion from absence. Do not derive active work from history.
3. S2 defines canonical format 1 CBOR and CDDL for edits. Separate root, edit,
   logical message, run, tool step, snapshot and device IDs. Bind causal edit
   heads independently of message parent edges. Define stable byte ordering,
   reissue provenance, bounded dependencies and exact version negotiation.
   Test bad lengths, unknown versions, collisions, malformed text and duplicate
   fields before accepting a byte stream. Keep a corpus of minimized failures.
4. Model edits and regenerations as new immutable branches. Preserve run
   boundaries and step order. Choose a common fallback for an absent cursor.
   Implement causal supersession, manual title preference, concurrent unpin,
   retained disputed settings, Todo alternatives and path-bound Compact inputs.
   Freeze each admitted context. A stale summary never changes a later path.
5. Specify bounded multipart commits for long answers and history. Respect
   512 KiB application payloads, 768 KiB records and 1 MiB frames. Expose
   complete verified units only. Put a budget on per-peer staging, offer
   backpressure and preserve local work when space runs out.

### S3 and S5 · Establish trust with minimal ceremony

1. Probe Ed25519, X25519, HPKE, canonical CBOR, pinned mutual TLS 1.3,
   ALPN, disabled early data and fresh session proofs. Run both initiator roles
   with a different certificate, stale proof and wrong recipient. Verify secure
   key persistence across lock, restart and reinstall. Select maintained
   providers only after interoperability, licensing and dependency review.
2. Android targets a minimum API of 26. [Android SSLSocket](https://developer.android.com/reference/javax/net/ssl/SSLSocket)
   lists TLS 1.3 from API 29. [Windows Schannel](https://learn.microsoft.com/en-us/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-)
   lists Windows 11 and Server 2022 as the first supporting releases.
   Test the actual configured provider on older and newer systems. If unsupported,
   keep local chat usable and explain sync unavailability. No silent downgrade.
3. Pair by short-lived QR and explicit confirmation. Verify a usable route
   for a PC without a camera. First device is administrator, additions default
   to member. Test concurrent roster changes, loss of the last administrator,
   revoked offline devices and one-key repair. Do not ask for a recovery key
   during ordinary pairing. Do not require an official account.
4. Expand all, selected or future history into explicit grants at the enrollment
   cut. Preserve exclusions. Reconcile roster before audience before content.
   Freeze disputed audiences. Recheck grants on send, fetch, receipt and apply.
   Exercise old history through the authorized cut and quarantine later edits.

#### Platform checks to preserve in client tests

An isolated Windows and JDK 21 loopback probe on 2026-12-17 established the
following baseline. Use fresh synthetic keys for each run, bind only to
loopback and keep pin validation local to the connection. Repeat with the
actual Android provider and application key stores before accepting S3.

| Probe | Observed result | Remaining client gate |
| --- | --- | --- |
| Published HPKE envelope with Bouncy Castle JVM 1.86 | Exact plaintext. Altered receiver key, encapsulation, recipient binding, header and ciphertext rejected | Android runtime and .NET opening the same inputs, then verifying inner signatures |
| Newly created P-256 certificate passed directly to SslStream on Windows | Credential acquisition failed with 0x8009030D | Exercise the intended non-exportable key store across process restart |
| Same test certificate loaded from a transient PKCS#12 in memory | Both connection directions negotiated mutual TLS 1.3 and agora-peer/1 and exchanged test bytes | Bind real Hello and Proof to the active roster and reject stale sessions |
| Wrong .NET pin, wrong JVM pin or mismatched ALPN | All six cases failed across the two connection directions | Add expired leaves, wrong purposes, early data and resumption cases |

The test certificate loading workaround must stay out of production key
management. A successful JDK handshake covers neither Android lifecycle
restrictions nor application-level authorization.

### S4 and S6 · Connect the two durable stores

1. Recheck current schemas before assigning migrations. Baselines are desktop
   SQLite 3 and Android ChatDatabase 52. Extend desktop migration backup coverage
   to the preceding live schema. Keep Room schema exports and migration tests.
   Test fresh, populated, interrupted, disk-full and pre-sync databases.
2. Store portable identity mappings, causal heads, verified records, unresolved
   parents, barriers, audience cuts and peer acknowledgements. Avoid a second
   message database. Allocate sync state only on first authorized use. Never
   enumerate all chats on startup. Snapshot an explicitly shared tree in pages
   with a consistent cut and capture concurrent writes after it.
3. Audit desktop SqliteConversation admission, settlement, actions, branches,
   agents, checkpoint, media and Fork paths. Audit Android ConversationRepository,
   ChatDao, SemanticMutationDao, ChatContextCompactDao, ForegroundSendAdmission,
   GenerationRunFinalizationExecutor and agent completion. For each mutation
   record the exact transaction, emitted fact and fault-injection test.
4. Commit a local fact and its outbox atomically. Sign and send outside locks.
   Apply verified inbound facts, graph updates, deduplication, barriers and
   frontier together. Suppress outbox echoes while retaining original records
   for authorized forwarding. Durably distinguish staged, applied and verified
   media. Crash before and after each write and ACK. Never acknowledge a gap.
5. Connect two isolated processes via inventory, want, transfer and receipts.
   Interleave local sends with remote previews. Assert one local live slot,
   unchanged branch cursor and zero provider, tool, timer, automation or
   subagent-completion callbacks from replay. Test disconnect during catch-up,
   lost final response, partial snapshot, unsupported peer and duplicate route.

### S7–S10 · Make data movement visible and recoverable

- Default sync and the per-installation new-chat preference off. Capture the
  override through the first accepted send. Failed sends and drafts stay
  private. Add scope, pause, device and pending-state controls to the existing
  Drawer and settings. Preserve local scroll, selection, search indexes and
  credentials. Test Compose, Avalonia and browser-originated mutations.
- Keep branch removal, local eviction, stop sharing, Trash and purge distinct.
  Implement the 30-day window and separate recovery of unseen work under a new
  identity. Preserve deletion evidence through snapshots, restore and compaction.
  Gate irreversible cleanup on clock-skew and replica retirement tests.
- Sign media manifests and subsequent indexes. Verify 256 KiB chunks and full
  hashes before use. Auto-transfer previews and small objects, fetch large ones
  on demand. Interrupt, corrupt and resume. Block generation when a required
  object is unavailable. Check references across Fork, drafts, queues and peers.
- Exercise a third peer as an optional always-on replica. Independently deploy
  the opaque mailbox with quotas, expiry, deletion and operator instructions.
  A relay stores encrypted deliveries only. Test exclusion on a shared host,
  background suspension, route changes, blocked endpoints and no route at all.
- Define a versioned encrypted archive, writer authenticity, streaming manifest,
  completeness proof and recovery drills. Test wrong owner, missing parts,
  rollback and lost devices. Keep the one recovery secret separate from backup
  storage. Ordinary imports remain local. A mailbox cache is insufficient.

### S11 · Admit remote work exactly once per logical request

1. Define canonical input and context descriptor bytes. Bind target, request,
   audience, immutable path, model, tools and attachments. Only authenticated
   direct Live packets reach admission. Reject stored, relayed or stale commands.
2. Start with user Create on an online target, a fresh two-party root and one
   pending source item. Commit request identity, digest and bound run before
   external work. Reconcile receipts and history in either order. Query never
   starts work. Persist cancellation before admission. Stop binds the exact run.
3. Add user Continue with an exact context match. Reject drift instead of
   falling back to the latest branch. Add restricted agent Create last.
   Enforce per-device, origin and capability Allow, Ask or Deny at the target.
   No L4/L5, onward delegation, Shell bypass or implicit child privilege.
4. Kill the target after admission and after a simulated tool side effect.
   Recover the same ledger entry. Surface uncertain external outcomes without
   automatic execution retries. Keep direct commands independent of sync replay.

## 5. Acceptance and release

Each case refers to the normative steps in the product contract. A passing
pure graph case supplies partial evidence only. Run each end-to-end case in both
directions with equivalent starting data. Compare shared content separately
from per-device UI state. Retain a redacted trace of every failure.

| Gate | Required scenarios | Invariants exercised |
| --- | --- | --- |
| S1–S2, repeat at S6–S7 | T04, T05, T06, T07 | I02, I03, I04, I05, I06 |
| S4–S7 | T01, T02, T03, T12, T13 | I01, I03, I07, I09, I10, I12 |
| S5, repeat at S10 | T11, T20, T21 | I01, I06, I07, I10, I12, I13 |
| S7–S8 | T08, T16, T18 | I01, I06, I11, I12 |
| S9, repeat at S12 | T14, T15, T19 | I02, I03, I07, I10, I12, I13 |
| S11 | T09, T10, T17 | I02, I07, I08, I10, I12 |

- Run desktop Release solution build and Agora.Runtime.Tests, then isolated
  AgoraDesktop.UiTests when wiring visible behavior. Run Android core:model
  unit tests, relevant Room tests and the repository build gate. Run paired
  tests with disposable profiles, synthetic keys and fake providers.
- Record first-list latency, incremental catch-up after a single edit, peak
  memory, on-disk journal growth, bytes transferred and idle wakeups against
  unsynced baselines. Include long chains, wide trees, huge replies, repeated
  reconnects and a low-storage device. Agree budgets from measurements before
  release. Never log prompts, keys or identifiers to reporting services.
- Block vendor destinations during pairing, direct transfer, mailbox delivery,
  Dispatch and recovery. Prove no protocol traffic reaches feedback or crash
  endpoints. Complete independent security review and the revocation drill.

### Open decisions and rollback

| Before | Required decision | Safe behavior while unresolved |
| --- | --- | --- |
| S2 | Review application encoding, ordering, multipart limits and context bytes | Reject unknown inputs |
| S3 | Select supported providers and camera-free pairing route | Isolated tests only where unsupported |
| S7 | Agree clock skew, deletion evidence lifetime and replica retirement | Retain barriers and suspend irreversible collection |
| S8–S9 | Choose auto-download limits, metered policy, route configuration and mailbox quotas | Defer costly transfers and report pending work |
| S9 | Q15, accept or mitigate disclosure of captured parcels after recipient key compromise | Keep asynchronous delivery disabled pending threat review |
| S10 | Archive writer verification and completeness rules | Never claim an unverified restore succeeded |
| S11 | Review exact context digest, target permission UX and uncertain outcomes | Refuse ambiguous execution |

Disable new Dispatch admissions first. Keep status and stop available for
accepted runs under existing permissions. Pause affected transports, preserve
outboxes, barriers and ledgers, and continue local chat with compatible writers.
If capture itself fails, fence writes to affected shared roots until they can
commit safely. Never silently discard edits, clear deduplication, downgrade a
live database or restore an old backup over newer data. Rehearse forward repair
on a copy and reconcile peer heads before resuming. Release and publication
require a separate decision.
