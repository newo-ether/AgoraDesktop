# Agora end-to-end transport v1

**Protocol candidate 2 · 2026-12-17 · Android and desktop**

This is a public wire specification for [conversation sync and Dispatch](crdt-sync.md).
It describes a design for review. No client support or security audit is implied.
The [CDDL schema](e2e-transport.cddl) defines field order and types. The
[interop vectors](e2e-vectors.json) fix the byte representation. Reject any
input that fails either the schema or the semantic checks below.

## 1. Independence and threat model

Compatible clients can be built and operated without vendor permission.
This edition pairs devices of **one owner**.
There is no official directory, default relay, STUN/TURN server, push service,
account, time server, key escrow, discovery seed, certificate authority,
remote feature flag or mandatory update check in this path. Neither a vendor
signature nor a registered client identifier is required.

Use an explicit address, a private network or optional local discovery. A user
can deploy an opaque mailbox. Loss of that mailbox cannot block local writes
or a reachable direct pair. Failure to connect leaves work pending. No call
to an Agora-operated endpoint is an acceptable fallback, even on first use,
pairing failure, recovery, expiry or network change. Optional ratings and crash
reporting have separate consent and transport. Never include sync identifiers,
addresses, QR payloads, keys, envelopes, transcripts, dumps of protocol buffers
or Dispatch activity in either. A build without those integrations must interoperate.

Assume an adversary controls DNS, discovery, routing, clocks supplied by peers
and every relay. They can drop, delay, rewrite, replay, duplicate, reorder,
partition or selectively hide messages. Protect confidentiality, authentication,
scope and replay safety. A compromised authorized endpoint can copy everything
it is allowed to read, make claims under its keys or suppress updates. A relay
can observe endpoints, mailbox linkage, sizes, timing and expiry. No protocol
can guarantee availability, immediate offline revocation, deletion of a past
recipient's copies or detection of every fork without later contact.

### What the defenses buy

Keep ordinary operation automatic. Require an explicit user decision for a
new grant, a change of trust or a recovery. Add a control only when its threat,
user cost and failure behavior are understood.

| Threat | Default defense | Residual exposure |
| --- | --- | --- |
| Hostile network or relay | Pin the peer, authenticate records and encrypt offline parcels per recipient. | Timing, size, availability and delayed delivery. |
| Lost ordinary device | Revoke its installation from an administrator. Grant no roster authority by default. | Already readable content and parcels sealed before revocation. |
| Compromised administrator | Require local confirmation for management and expose the device list. Keep recovery secrets off administrators. | A compromised administrator can change membership and grant privileges it controls. Honest devices need to learn of revocation. |
| Stolen backup | Encrypt to the owner's public backup key. Keep the recovery credential elsewhere. | Possession of both the credential and backup defeats this protection. |
| Replay or injected command | Admit only live, authenticated, locally authorized requests with durable deduplication. | A compromised sender can assert intent. Local tool policy still applies. |
| Later compromise of an offline receive key | Separate per-installation keys and remove compromised installations. | Previously captured parcels may be readable. See section 6. |

## 2. Fixed profile and notation

| Use | Required v1 profile |
| --- | --- |
| Live channel | TCP with [TLS 1.3](https://www.rfc-editor.org/rfc/rfc8446.html), ephemeral key exchange, mandatory support for P-256 and TLS_AES_128_GCM_SHA256. No early data, PSK, resumption, fallback or plaintext negotiation. |
| TLS credentials | Dedicated self-signed X.509 ECDSA P-256 leaf per role, SHA-256 signature, digitalSignature, CA false, appropriate clientAuth/serverAuth EKUs. Pin SHA-256 of DER SubjectPublicKeyInfo. |
| Portable signatures | Pure [Ed25519](https://www.rfc-editor.org/rfc/rfc8032.html) with 32-byte public keys and 64-byte signatures. No prehash mode. |
| Offline encryption | [RFC 9180 HPKE](https://www.rfc-editor.org/rfc/rfc9180.html) Base mode, KEM 0x0020 DHKEM(X25519, HKDF-SHA256), KDF 0x0001 HKDF-SHA256, AEAD 0x0003 ChaCha20Poly1305. |
| Encoding | [RFC 8949 §4.2.1](https://www.rfc-editor.org/rfc/rfc8949.html#section-4.2.1) deterministic CBOR, restricted by [RFC 8610 CDDL](https://www.rfc-editor.org/rfc/rfc8610.html) in this directory. |
| Hash | SHA-256, raw 32 bytes. Lengths count octets. Times are unsigned Unix seconds in UTC. |

Use maintained cryptographic libraries. Generate all private keys, challenges,
invitations, tokens, parcel IDs, enrollment IDs, request IDs and root IDs with
the OS cryptographic RNG. Never derive one key type from another. Reject invalid
points, all-zero X25519 shared secrets, noncanonical signatures, identity or
small-order signing keys, invalid lengths and duplicate keys. Store private
keys and pending plaintext using device-protected storage. Keep them out of
ordinary archives, logs, telemetry, command lines and shared clipboards.

- C(x) is the exact encoded CBOR item. H(x) hashes bytes. D(label, fields...)
  is C(["agora/1/" + label, fields...]). The label and prefix are one text
  string. Structured fields are embedded arrays unless explicitly typed as
  byte strings. No extra hashing or text-to-hex conversion before signing.
- Only definite arrays, shortest unsigned integers through 2^63−1, byte strings,
  valid UTF-8 text, booleans and null are allowed. No maps, duplicate set
  members, tags, floats, padding or trailing bytes. Preserve string bytes.
  Order every set of IDs by unsigned lexicographic byte order. Sort roster
  entries by device ID and capabilities by UTF-8 bytes. Reject unsorted sets.
- One frame is uint32 big-endian length followed by C(packet). Length excludes
  the prefix and must be 1..1,048,576. Read exactly before decoding. Maximum
  depth 16, 8,192 total items, 1,024 entries per array and 4,096 bytes per
  text field. Enforce limits before allocation and after decryption. No
  compression. Timeout or EOF within a frame discards the incomplete frame.
- Each record is [t, Ed25519.Sign(sk, D("record", t))] where t is C(statement)
  carried as a byte string. Object ID = H(C(record)), including the signature.
  Recheck canonical encoding for embedded bytes. Verify before advancing any
  durable cursor. The signing key comes from trusted local state, never solely
  from a packet. A signed record alone is not permission to perform an action.
- The first packet item selects its schema. Reject unknown kinds, wrong roles,
  wrong channel, additional fields, unsupported versions and invalid state
  transitions. A different major version needs a different ALPN and domains.
  Never retry with weaker protection. Payload format negotiation is separate.

## 3. Owner, devices and pairing

### One recovery credential

Generate one random 32-byte secret R at setup. Never accept a user-chosen
password in its place. Derive two keys internally with [HKDF-SHA256](https://www.rfc-editor.org/rfc/rfc5869.html).
Use R as IKM, 32 zero bytes as salt and 32 output bytes for each derivation.
The info strings below are literal UTF-8 bytes with no terminator.

- `agora/1/owner` yields the Ed25519 owner signing seed. O is its public key.
- `agora/1/backup` yields the X25519 backup private input. P is its public key.

Offer one offline recovery file or QR containing `agora-recovery-v1.` and
unpadded base64url of C([1, R, O]). Recompute O and compare with the stored
value and expected owner. This detects mistakes, not malicious substitution
of the entire recovery kit. Never accept it in the pairing scanner. Neither
R nor either derived private key belongs in the roster, device credentials,
mailboxes, archives or ongoing sync. Discard them after setup or recovery.
Compromise of R compromises both functions. A new owner identity and fresh
pairing are necessary after disclosure.

The owner signs the first device list. Administrators use their own device
signatures for everyday changes. No administrator needs R. A trusted device
can create an encrypted backup using P without the ability to open previous
backups. Device sync keys remain independent of R.

An installation generates separate Ed25519 record, X25519 receive and TLS
keys. Its descriptor K is [signing public key, receiving public key, TLS pin].
Device ID = H(D("device", K)). Rotate any of those keys by enrolling a new
installation and retiring the old one. Certificate renewal using the same
SPKI is allowed. Only an authenticated, explicitly provisioned key transition
may replace a pin. Never accept an unexpected key on first network contact.

### Owner roster

A roster is a kind 1 record. Genesis is owner-signed (owner = signer = O)
with generation 0, no parents, one administrator, no retirements and the
backup public key P. Every successor preserves O and P. A roster entry holds
a device descriptor, unique 16-byte enrollment ID, history choice and role.
History 0, 1 and 2 mean future only, selected and all eligible. They bound
initial distribution. A per-root grant is still required. Role 0 is member,
1 administrator. Neither role confers a right to another root or to Dispatch.

For a normal successor, require exactly one verified parent, generation + 1
and a device signature from an administrator **in that parent**. Never trust
a role claimed in the proposed list. Require explicit local user confirmation
for each addition, role change or removal. A new device defaults to member.
Only the role of a retained entry may change. Keep at least one administrator,
at most 64 active devices, and the cumulative set of retired IDs. Permanently
retire every removed identity. Reject overlap, key reuse, silent replacement
and missing ancestry. A member cannot promote itself or authorize a peer.

Persist the verified chain and head. Incomparable heads freeze new grants,
sensitive transfers and execution. Present a single reconciled list. Require
a reviewed successor signed by an administrator common to all parent heads
or the recovered owner. Use generation max + 1, all heads, the union of
retirements and reviewed survivors only. Never combine new privileges
automatically. The owner may also replace lost administrators during explicit
recovery. Ordinary stale records cannot downgrade the trusted head.

### Pairing sequence

1. An unlocked administrator shows a single-use invitation for at most
   120 seconds. Encode `agora-pair-v1.` plus unpadded base64url of C(invitation).
   Include O, inviter K, invitation ID, expiry and up to four explicit address
   hints. No recovery material or bearer access. Reject noncanonical input,
   arbitrary URLs, userinfo and redirections. Show where the connection goes.
2. The candidate generates fresh K and opens a dedicated TLS server-authenticated
   connection with ALPN `agora-pair/1`, pinned to the inviter in the QR. Allow
   Join, Grant, failure and only the roster transfers needed for verification. The candidate sends Join signed
   by its new signing key over D("join", H(C(invitation)), K, nonce).
3. Compare the first 16 bytes of H(D("compare", H(C(invitation)), H(C(join)))).
   Prefer a return QR and automatic local comparison of all 16 bytes. Only
   offer manual comparison of the same value in groups of four hex digits
   as a fallback. Never ask the user to type a cryptographic fingerprint.
   A device name or a scanned invitation alone is insufficient. Bind one
   candidate per invitation. A mismatch, expiry or denial burns the invitation.
4. The administrator reviews the candidate, history choice and role. Persist
   the device-signed successor and burn the invitation atomically. Send the
   roster chain from genesis through the parent in order using packet 7,
   then Grant with the invitation ID, H(C(join)) and signed successor.
   The new entry's enrollment ID is the first 16 bytes of the join hash.
   Verify the chain from O, the inviter's administrator status in the parent,
   its signature, one matching addition, selected role and history choice.
   Reject any other roster mutation in this grant. Pin the approved head.
5. Close the pairing channel. Open a fresh mutually authenticated peer session
   before transferring history. An interrupted enrollment is reconciled against
   the same signed roster. Do not silently issue a second identity or grant.
   A device missing the roster can obtain the signed chain via an already
   trusted peer, an offline transfer or its own encrypted mailbox.

### Recovery after device loss

Prefer linking from a surviving administrator. Otherwise use R locally to
restore O and P, enroll a fresh administrator and retire lost installations
against a verified head. Without a trustworthy head, start a **new genesis**
for O with fresh device keys. Treat the genesis ID as the trust boundary.
Never merge unrelated genesis chains, even with the same O. Re-pair surviving
devices explicitly. An isolated old network cannot be remotely disabled by
a reset on a new device.

An eligible encrypted backup wraps a fresh 32-byte archive key using the
section 2 HPKE suite and P. Use info = D("backup", O), AAD =
D("archive", O, backupID, manifestHash), a fresh random 32-byte backupID
and the SHA-256 of the authenticated archive manifest. Keep the resulting
enc and ciphertext with the archive. On restore recompute P, verify the
owner binding and open the wrapper. Verify archive integrity, origin and
completeness before importing history locally. HPKE Base alone cannot
authenticate the backup writer. Archive layout, writer proof and streaming
verification belong to the encrypted backup profile. Never label an ordinary
export or a relay queue as such a backup.

Restoration never re-enables grants, schedules, uploads or pending commands.
The key cannot replace missing bytes, reconstruct device private keys or
decrypt arbitrary mailbox parcels. No vendor reset exists.

## 4. Routes and authenticated sessions

### Reachability

Start from user-entered host and port, a pairing hint, or a remembered
verified peer address. DNS resolution is limited to configured hosts. A VPN
is just another route. Optional, user-enabled LAN discovery uses link-local
[mDNS](https://www.rfc-editor.org/rfc/rfc6762.html) and
[DNS-SD](https://www.rfc-editor.org/rfc/rfc6763.html), service
`_agora-sync._tcp.local.`, random per-listener instance label, SRV port
and TXT `v=1`. Never announce an owner, device key, conversation ID, mailbox,
pairing code or stable device name. No automatic router port mapping, WAN
scan, unsolicited pairing or use of public discovery services. Address hints
are untrusted and may only direct a pinned connection within allowed interfaces.

Each TLS role uses a separate listener or strict ALPN dispatch. Check the exact
selected ALPN, leaf signature, validity, key usage, purpose and constant-time
pin match before accepting application data. Scope private pin validation to
this connection. Do not weaken global certificate validation, follow redirects
or fetch certificate URLs. The authenticated service identity is the configured
key. A hostname, Web PKI certificate or discovery result alone cannot replace it.
Use a 15-second handshake deadline, 30 seconds per partial frame and bounded
per-address concurrency. Close on timeout. Reconnect with jittered backoff,
never silently reroute a command to another device.

### Direct peers

Use ALPN `agora-peer/1` with mutual TLS. Each side proves possession of its
registered TLS key. Require both pins in the local active roster of the same
owner. Never allow an unknown candidate on this listener. Match the dialer's
intended destination to the authenticated device.

1. Client sends Hello with role 0, server replies with role 1. Each includes
   O, its own device ID, a fresh nonce and its current roster ID. Match both
   roles and both TLS pins to the descriptors. Reject reflections and self.
2. Compute S = H(D("session", clientHello, serverHello)). Each sends Proof,
   an Ed25519 signature over D("proof", S, ownRole) using its record key.
   The client sends its proof first. Require both proofs on this exact TLS
   connection. A proof can never substitute for TLS client authentication.
3. A roster mismatch permits only roster inventory, retrieval, verification
   and errors. Resolve ancestry, close, then reconnect with fresh nonces.
   Require matching authorized heads before any history or execution. A
   newly learned retirement immediately invalidates the affected session.
4. Once established, process inventory, retrieval, records and direct commands
   on the same ordered connection. Either peer can initiate an exchange.
   Disallow a second Hello or Proof. A reconnect always has a new S. Discard
   unfinished session state but retain durable changes and deduplication data.

## 5. Audience and replication

### Scope records

Content kind 2 is a signed, versioned audience for one random 32-byte root
incarnation. Each record's object ID is a scope version. An initial record
has no predecessors, cut or enrollment reference. Its active creator must
be included. Readers are nonempty active device IDs in the referenced roster.
All authorized replicas can contribute history within that scope. Execution
and management have independent checks. A restricted scope disallows bulk
history admission, including for two-party Dispatch. An ordinary conversation
with exclusions must not re-add those devices through bulk enrollment.

A scope change names its previous scope heads, current roster and a cut of
accepted edit heads. Require explicit local user intent and a signer authorized
in every prior head. A reader addition requires an explicit per-root grant.
For pairing, bind a grant to the added device's enrollment ID and verify its
history choice. A bulk action expands to eligible per-root records only.
The device receiving an invitation cannot grant itself access. A future-only
enrollment receives new roots created with its membership in the creator's
roster. A subsequent manual grant to an older root requires separate consent.
Constrain the audience at send time even if the original author was offline.

Intersect the current audience with the active roster before sending, serving
a missing dependency, displaying a new remote change or admitting a command.
Propagate removals to affected previous members via the signed control chain
without sending new content. On conflicting scope heads, keep replication of
control records available, freeze affected content distribution and commands,
and require a reviewed successor covering all heads. Require a common
authorized signer or an owner-signed repair. Do not union conflicting grants.
A removed device must never obtain new parcels from a peer aware of removal.

Check authorization again when draining the outbox. Cancel pending uploads
addressed to removed devices and retire their mailbox write grants. Previously
deposited parcels may still be collected and decrypted by a former recipient.
Local removal cannot retroactively protect that material. Honest peers must
stop accepting new writes from the removed identity when they learn of the
removal, even if the sender supplies an older signed roster.

Old signed history is admissible under its historical authority only through
the accepted cut and its ancestors. Preserve concurrent additions outside
that cut for review. A still-authorized device may explicitly reissue them
under the new scope with their original logical identities and provenance.
Otherwise keep them private. Never translate an old command into a fresh one.
A root deletion barrier takes precedence over every scope transition.

### Exchange

A replica first reconciles roster heads, then advertises eligible scope heads
and edit heads. No shared global catalog is needed. Advertise a root only
to an eligible peer or to deliver its access removal. Treat discovery of a
new root as provisional until the signed scope chain verifies.

| Packet | Valid use after authentication |
| --- | --- |
| 5 Inventory | Type 0 has null root and roster heads. Type 1 lists scope heads for one root. Type 2 lists edit heads for one root. Each message adds hints. Missing entries never imply deletion. |
| 6 Want | Request 1–128 exact object IDs learned from a permitted inventory, dependency or manifest. Do not answer an arbitrary hash oracle. |
| 7 Transfer | Exactly one signed record of kind 1–5. Recheck requester access for every record. A forwarding peer may differ from the original signer. |
| 8 Live | Direct command or receipt only. Require the authenticated peer's own signature. |
| 9 Failure | Connection or referenced operation error. Never an execution receipt. |

Split large inventories into independent batches of at most 128 heads. Follow
parent IDs recursively until all dependencies are durable. Limit outstanding
requests to 128 per connection. Retry missing items through another eligible
path. No trust in a largest counter or a relay cursor as causal coverage.

- Kind 3 carries one immutable application change. Parents identify preceding
  edit records within this root. Initial edits can have no parents. Forbid
  cycles, dependencies on another root and ambiguous logical identities.
  Changes are keyed by object ID and applied once. Distinct intentional edits
  must include distinct logical IDs in their payload. Format 0 is reserved for
  inert fixtures. Format 1 is the separately versioned conversation payload.
  Reject unsupported formats without acknowledging application. Never execute
  payload bytes as a protocol message.
- Kind 4 carries a chunk of at most 262,144 bytes. Its manifest is a signed
  edit ID. The application manifest must bind a random file ID, exact byte
  count, ordered chunk hashes and full-file SHA-256. Use zero-based indices
  and full-size chunks except the last. Fetch missing chunks by the object IDs
  advertised in a subsequent signed attachment index edit. Require matching
  scope, digest, index, declared count and final length before use. No remote
  path, decompression or implicit execution. A thumbnail is a separate object.
- Kind 5 is a signed delivery receipt addressed to a particular device for one
  object. State 0 means durably staged, 1 applied, 2 verified media available.
  State 2 is meaningful only for a verified attachment manifest. Bind signer
  and recipient to the transfer. Never acknowledge another acknowledgement.
  A relay acknowledgement is not a kind 5 receipt.
- Commit a local change with its outbox. Commit received changes, deletion
  barriers, deduplication IDs and the applied frontier atomically. Quarantine
  malformed, unauthorized or unresolved records separately. Do not advance an
  applied frontier on partial input. Duplicates may elicit a cached receipt.
  Rerun inventory after reconnect. Retain authenticated deletion evidence
  across journal compaction and data restore.

## 6. Asynchronous end-to-end envelopes

A user-operated relay holds opaque parcels. It has no owner key, reader role,
command authority or trusted clock. Use one independent envelope per recipient
and record. This trades bandwidth for simple per-device removal and avoids a
permanent conversation key shared by all devices. A peer forwarding historical
work signs its own delivery while preserving the original signed record.

### Seal

1. Check current authorization of both endpoints. Resolve recipient B's
   X25519 public key from its authenticated descriptor. Select its provisioned
   mailbox. Generate a new random parcel ID. Build header = [1, mailbox,
   parcel, expiry]. Default expiry is seven days, maximum thirty days after
   sealing. Mailbox retention is independent of Trash.
2. With sender A, current roster ID rosterID and signed record X, compute
   L = D("letter", header, O, A, B, rosterID, H(C(X))). Sign L with A's Ed25519
   device key. Plaintext = C([1, O, A, B, rosterID, X, signature]).
3. Use RFC 9180 single-shot Base Seal with info = D("parcel", O, B),
   aad = C(header) and that plaintext. Generate a fresh ephemeral key for
   each seal. Output envelope = [header, enc, ciphertext]. The 32-byte enc
   is the HPKE encapsulated key. The ciphertext includes the 16-byte AEAD
   tag. HPKE derives the nonce internally. Do not add a second nonce, reuse
   the context or construct a nonce from timestamps.
4. Persist the exact sealed bytes before retry. Retry the same parcel byte
   for byte. If expiry or mailbox changes, reseal with a new ID and fresh
   randomness after rechecking access. Never upload commands or credentials.

### Open

Enforce the frame and mailbox limits first. Select only the matching local
mailbox and recipient key. Verify expiry and version, then perform single-shot
Open with the exact info and AAD above. Release no plaintext before AEAD
verification. Check canonical encoding, O, intended B, roster ancestry,
registered sender A, letter signature, object signature, record class,
historical authority, current access and replay state in that order. Stage
unknown dependencies under strict bounds. A roster update may carry a new rosterID
only after independent roster signature, role and ancestry validation. Refuse
unresolved authority for all data and execution.

HPKE Base does not authenticate the sender. Anyone with a public key could
seal a parcel. Both signature checks are mandatory. Reject a validly encrypted
kind 6 or 7, even if every signature verifies. On any invalid ciphertext or
signature give no detailed decryption oracle. Discard and bound repeated work.

**Security limit.** Recorded parcels can be decrypted after compromise of the
matching long-term recipient key. [RFC 9180 §9](https://www.rfc-editor.org/rfc/rfc9180.html#section-9)
does not provide forward secrecy against that compromise. Direct TLS sessions
use ephemeral key exchange. Do not claim asynchronous forward secrecy or
post-compromise security. If those are release requirements, review a ratchet
or group protocol before adoption. Do not silently mix profiles.

## 7. User-operated mailbox

Use a separate TLS connection with ALPN `agora-mail/1` and a server SPKI pin
obtained directly from the operator. Provision host, port, pin, random mailbox
ID and independent high-entropy read and write tokens out of band. Prefer one
mailbox per sender/recipient pair. The recipient alone receives read access.
Share write access only through verified channels. Authentication tokens are
opaque 32-byte secrets, never URLs, discovery records or logs. Rotate them and
the mailbox binding on compromise. A malicious operator may know them. They
control storage resources only. Envelopes remain independently authenticated.

One outstanding operation per connection. Only packets 9–14 are valid.

| Operation | Response and state |
| --- | --- |
| 10 Put | Verify write token, size, expiry and quota. Persist immutable envelope by mailbox and parcel ID, then return 14 Ack naming that ID. Same ID plus identical bytes is idempotent. A different body under the same ID is a conflict. |
| 11 Get | Check read token. Return 12 Page with items in strictly increasing positive mailbox sequence above the exclusive cursor, starting at 0 for an initial request. Limit to 32 envelopes and the frame bound. |
| 12 Page | Next equals the last returned sequence or the input cursor for an empty page. More requires progress. Never reuse a sequence in a mailbox. Persist received bytes before moving the local retrieval cursor. |
| 13 Drop | Require read token and 1–128 parcel IDs. Return 14 Ack after removal. Already absent items are safe to acknowledge. Never treat Drop as deletion of a conversation. |
| 14 Ack | Names one mailbox and exactly the requested item IDs. It only describes relay storage. It conveys neither application delivery nor command acceptance. |

Envelopes must fit both Put and a single-item Page. Limit C(envelope) to
900 KiB. Refuse unprovisioned mailboxes. Enforce finite byte, item and rate
quotas per operator policy. Reject new writes over quota explicitly. Never
evict unexpired history silently as a normal delivery mechanism. Drop only
after durable local receipt or explicit quarantine disposal. Reconcile with
signed receipts and direct inventory after missing, duplicate or rolled-back
pages. Rereading from zero is safe. Use the reverse mailbox for receipts or
send them when next connected. No reverse route means delivery is unknown.

## 8. Live Dispatch

Only the authenticated direct peer channel carries packet 8. The target is
the connected installation, never a relay or an arbitrary route named by the
sender. Reject on the wrong channel before parsing command input. A stored
conversation, receipt, application edit, imported archive or mailbox letter
can never authorize execution.

### Request and admission

For command kind 6, authenticate the signer A as the connected peer, check
destination B = self, session = S, current authority and exact action.

| Action | Run and body |
| --- | --- |
| 0 Create | Null run. Body = C(intent) with fresh proposed root, null scope and context. Audience is exactly A and B. |
| 1 Continue | Null run. Body = C(intent) with exact root, accepted scope ID and immutable context digest. Reject stale or missing inputs. |
| 2 Query | Null run, empty byte string. Return the latest receipt for this request signed under the current S. Never start work. |
| 3 Cancel | Null run, empty byte string. Atomically prevent pending admission including a later delivery of this ID. If already admitted, report its actual state. |
| 4 Stop | Exact accepted run ID, empty byte string. Only the target can stop this run. A late Stop returns its terminal outcome. |

Origin 0 denotes the local user interaction path, 1 an agent tool. The
origin is an assertion by the authenticated device. It cannot prove a human
gesture on a compromised peer. Untrusted input must not set it. Require local
target confirmation when origin cannot be trusted. Only the user path may
request Continue in v1. No onward delegation or generic remote administration.

Model is a nonempty logical identifier. Capabilities are an exact allowlist
from `generate`, `read-files`, `write-files`, `shell`, `mcp`, `web`.
Require generate. Reject unsupported values, missing device mappings, missing
required manifests and silent substitutions. Apply the narrower of the request,
device policy and local grants to every tool and child. Ask for confirmation
on the exact reviewed input, model, workspace and capabilities. Shell and
local file safety checks remain mandatory where configured.

Input is opaque application bytes. Bind attachment manifest IDs in application
order inside the input and the corresponding sorted unique set in intent.
For Continue the application supplies a canonical context descriptor including
ordered selected message IDs, run boundaries, source versions, instructions,
configuration and summary digests. Context = H(D("context", descriptorBytes)).
Require a supported descriptor and payload profile on both peers. Never
execute the inert fixture in section 10. Without this application agreement
the transport must return unsupported rather than interpret arbitrary bytes.

For Create and Continue compute
`H(D("request", O, A, B, requestID, action, body))`. The ledger key is
(O, A, B, requestID). Exclude S from the request digest so a reconnect can
authenticate an identical retry under a fresh S. Compare the full digest.
A mismatch is a conflict. A prior cancellation blocks either start action.
Require authenticated Query on reconnect before any user-approved retry.
Target confirmation expires after 120 seconds of monotonic time or on
disconnect before admission. Never carry approval into another session.

Persist the pending identity before asking. Serialize Cancel and admission.
Commit deduplication, admission, run identity, input, root or branch binding,
receipt and outbox together **before** launch. Recheck grants and session
at commit. Treat disconnect after admission as unknown delivery. The target
can keep working. A repeated request receives the previous logical outcome,
never a fresh execution. Keep compact deduplication and cancellation records
for the lifetime of the requesting identity. Reinstallation changes identity.
Do not auto-reissue a request after losing its local ledger.

### Receipts and crash boundaries

Kind 7 is signed by B for A and bound to the current session. Revision increases
strictly per logical transition. Same revision may be re-signed for a fresh
session only with identical semantic fields. Reject contradictions, query the
target and never regress progress. After admission, root and run are mandatory
and immutable. Result is the terminal history object ID when available.

| Code | Meaning | Allowed successors |
| --- | --- | --- |
| 0 | Waiting for authorization | 1, 6, 7, 8, 9 |
| 1 | Admitted | 2, 3, 4, 5, 10, 11 |
| 2 | Running | 3, 4, 5, 10, 11 |
| 3 | Stop requested | 4, 5, 10, 11 |
| 4 | Completed | Terminal |
| 5 | Failed | Terminal |
| 6 | Cancelled before admission | Terminal |
| 7 | Denied | Terminal |
| 8 | Expired | Terminal |
| 9 | Busy or context unavailable | Terminal for this request |
| 10 | Outcome uncertain | Reconciliation to 4, 5 or 11 only |
| 11 | Stopped | Terminal |

A cancellation may create state 6 before state 0. A stopped run has its own
terminal outcome. An uncertain external call requires
explicit reconciliation, never blind execution. A completion arriving before
history means “completed, syncing result”. History arriving first cannot
authorize a start. Revoke live sessions and pending grants on a known access
change. Stop affected work as far as possible. During a network partition
neither peer can prove a remote revocation has not occurred elsewhere. For
privileged operations require fresh target-local approval when authorization
is in doubt. Never advertise a guarantee of globally instantaneous revocation.

## 9. Failures and resource limits

Failure codes are 1 malformed, 2 unsupported, 3 unauthenticated, 4 forbidden,
5 missing dependency, 6 conflict, 7 expired, 8 quota, 9 retry later and
10 unknown outcome. Use a reference ID only if the other party is entitled
to know it. Before authentication, silently close on failure. Do not reveal
whether another conversation exists. Never echo raw input, keys or exception
messages. End the session on malformed frames, bad proofs, invalid signatures,
cross-channel commands or unexpected version. A transport error never settles
an admitted command.

Limit a signed record to 768 KiB and application payloads to 512 KiB.
Enforce per-peer staging budgets and explicit backpressure. Do not allocate
from unvalidated counts, recurse indefinitely, block unrelated roots or drop
local edits to satisfy a quota. A quota error leaves the item pending. Apply
a maximum 120-second skew allowance for invitation and parcel checks. Use
monotonic deadlines for live prompts. Warn and refuse new time-sensitive
authorizations if the clock is unreliable. Never determine causal order or
erase deduplication data from wall time.

## 10. Interoperability and release gate

The [public fixtures](e2e-vectors.json) contain hexadecimal bytes, with no
production keys. Use a simulated Unix time of 1799999900. Private test seeds
are a single byte repeated 32 times, 0x01 and 0x03 for sender and recipient
Ed25519, 0x02 and 0x04 for their X25519 keys, 0x05 for R.
The two synthetic P-256 TLS private scalars are 1 and 3. Never install these
keys. The fixture uses synthetic enrollment IDs for an already paired roster.

1. Recompute O and P from R, the two descriptors, device IDs, owner signature on genesis,
   administrator signature on its successor, roster hash, both Hello frames' bodies, S and the client
   Proof. Verify the scope and edit signatures and object hashes. The edit
   contains format 0 test bytes. The frame includes its four-byte length.
2. Unwrap the test archive key (32 ASCII k bytes) using backupID and
   manifestHash. Reject altered AAD and a different recovery key.
   Open the supplied envelope with the recipient key. Check info, header AAD,
   plaintext, delivery signature and contained signed edit byte for byte.
   Use the fixed received enc value for Open. Fresh Seal results are randomized.
3. Flip a bit in the key, encapsulation, recipient binding, header or ciphertext.
   Each must fail. The invalidSignatureEnvelope decrypts successfully but
   fails the letter signature. It must never reach storage as valid history.
4. Verify the direct Create packet and request digest. The request ID contains
   32 ASCII q bytes. Reject this packet as Transfer, through any mailbox, under
   another session, on an unintended target or with altered intent.
5. Test replay, skipped parents, competing scope heads, roster rollback, a
   lost acknowledgement, cancellation before admission and a crash after
   external execution. Repeat across Android and desktop with all vendor
   endpoints blocked. Capture outbound destinations with no peers configured,
   two LAN peers, a user relay, revoked devices and an unreachable target.
   Check that feedback and crash features are dispensable and never contacted
   by protocol operations.

Before deployment require independent security review, two interoperating
clients, negative parser tests, a recovery and revocation drill and the
[product acceptance cases](crdt-sync.md#8-acceptance-scenarios). Publishing
this design or opening the example envelope satisfies none of those deployment
gates by itself. The application payload schema, platform key stores, local UI,
resource budgets and operator deployment tooling remain separate work.
