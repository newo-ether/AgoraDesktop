# Two-device text sync prototype

This is the first user-testable slice of the [implementation plan](sync-implementation-plan.md).
It exercises S6 with selected S2–S5 features. It does not qualify those phases
for a production release. The [product contract](crdt-sync.md) and
[transport profile](e2e-transport.md) remain the targets for later phases.

## Trying the prototype

1. On a private network open Settings → Device Sync on Windows. Check the
   proposed local IPv4 address before choosing Pair Device. This starts a
   listener on that address, TCP port 39453. The UI can display a separate
   one-time owner recovery credential. Keep it offline and private. It does
   not contain chats. This prototype has no recovery import screen.
2. Open Device Sync on Android. Scan the invitation QR or paste the
   `agora-pair-v1.` invitation, check the displayed address and connect.
   Compare every group on both screens before confirming on Windows. A new
   invitation is required after cancellation, failure or the two-minute timeout.
   If confirmation was interrupted after Windows saved membership, forget
   that pairing before starting again.
3. Choose an ordinary, settled text chat on either device. This shares its
   title, committed text branches, visible model labels and subsequent
   supported text additions. Other chats stay local. Use a test conversation
   without private information during evaluation.
4. Disconnect one peer, continue on both, and reconnect. Inspect both replies
   through the ordinary branch controls. Each device keeps its selection.
   A received transcript cannot start a model, tool, task or agent. Select
   a local model separately when needed for a new request.
5. Pause to keep a pairing without transferring. Stop sharing a chat to
   retire that local grant. Forget a device to retire all local grants for
   the pair. Neither operation recalls data already sent. Forget on both
   sides before enrolling a replacement. Firewall configuration is left to
   the operator. A changed listener address requires a new pairing.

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
- Active limits per pair are 128 shared roots. Each root allows 256 terminal
  runs, 512 messages and 384 KiB of UTF-8 text including title and model
  labels. Titles and individual model labels are bounded to 4096 UTF-8 bytes.
  Media, tools, live runs and automation are outside this prototype. Unsupported
  histories may be refused or remain pending.
- Additions only. The initial title is copied on creation. Changing the title
  locally does not arbitrate a shared rename. Existing branch selection,
  credentials, drafts, prompts, attachment paths, reasoning payloads, model
  configuration and execution state stay local. All selected text, including
  sensitive material pasted into messages, is shared with the approved peer.
- Deleting a shared conversation locally retires its binding. Deleting or
  rewriting a previously shared message can pause that root. Stop sharing
  and explicitly share again to start a fresh incarnation. Old remote copies
  remain independent. Shared Trash, purge, field conflicts and causal
  reissuance remain later work.

## Prototype exchange

The two-member roster hash identifies the pair. The current implementation
uses restricted direct exchange with a complete signed snapshot per sender.
Each side signs its own two-reader scope assertion for that root. There is
no scope change, ancestry reconciliation or forwarding in this profile.
These assertions cannot be used as a multi-device grant chain. The Android
sender goes first. A roster inventory with the agreed head ends each batch.

Each root advertises a scope object ID and an edit object ID. The receiver
requests both or returns a cached applied receipt for an unchanged digest
still bound to the pair. The sender rechecks the grant before transfer.
The receiver checks both signatures, object IDs, owner, signer, audience,
root, format and graph. State 1 is returned after a successful store commit
or verified duplicate. A rejected root remains pending. A new transport
session can repeat the exchange without replaying any user action.

Format 1 in this test profile uses deterministic CBOR arrays. Identifiers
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
The existing conversation plus its binding supplies pending additions after
restart. There is no separate incremental outbox yet. Crash-safe multipart
delivery and signed incremental edit history must precede wider rollout.
Do not silently reinterpret prototype payloads when extending this format.

## Verification and rollback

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
local selection, replays history, shares a second root in reverse and forgets
the peer. No model credentials or production profiles are used.

SQLite advances to schema 4 with a pre-migration backup and Room advances to
53. Pause sync first if a problem occurs. Preserve the upgraded stores and
repair forward. Older applications may reject the upgraded schemas. Do not
overwrite current data with a pre-migration backup.
