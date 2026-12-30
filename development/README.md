# AgoraDesktop Development Contract

Current implementation, 2026-12-30. The milestone sections below record
prior delivery decisions. Use the current ownership and acceptance contracts
when a milestone describes an earlier shell.

## Current application boundaries

- [Chat, presentation and remote controls](desktop-parity.md#chat-ownership-and-submission)
  covers selection lifetimes, durable queue handoff and native context projection.
  The window composes feature controllers and owns their navigation lifetime.
- [Settings](desktop-settings.md) identifies the state, editor and commit boundary
  for each setting. Resolve provider credentials off the UI thread and outside the
  automation gate. Recheck the selected configuration before a request or commit.
- [Packaging](linux-desktop.md#platform-source-selection) separates Windows
  and Linux implementations from their shared development build.
- Run [the baseline](verify-baseline.ps1) with the intended Android source tree.
  [Architecture limits](Architecture/limits.tsv) apply across all partial files.
  Review field writes, selection lifetimes and public callers before tightening
  a limit.

### Partial classes

Keep each hand-written class in one file by default. Use `partial class` only
when a concrete integration requires the same type, such as Avalonia XAML
code-behind or a source generator. State that requirement in review for each
new partial type or additional hand-written part. Generated members justify
the code-behind declaration only. File length, feature grouping and convenient
access to private fields do not justify another part.

For existing types such as `MainWindow`, `DesktopRuntime` and
`SqliteConversationStore`, keep fixes with the responsible code. Give new
independent behavior to a cohesive owner with narrow inputs. Do not spread
state writes through extension methods or pass the entire runtime to a helper
just to move lines. Review all parts together, including who writes each field,
owns cancellation and commits each transaction. Preserve one authority for
each invariant when extracting behavior. The architecture check measures
aggregate growth. Reviewers must also verify the need for each split.

## Windows and Linux

[Desktop platforms and Linux packaging](linux-desktop.md) defines the current
host boundary, setup targets and acceptance checks. This scope supersedes the
Windows-only assumptions in earlier milestones below. Keep platform services in
their owning project's platform directory. Resolve behavior at construction,
including UI controls, instead of scattering operating system checks in features.

## Cross-device product design

[CRDT conversation sync and Dispatch](crdt-sync.md) defines the first-edition
product contract for Android and desktop. It covers scope, defaults, conflict
handling, execution authority and acceptance scenarios. It describes planned
behavior. The phase records below document earlier work on this repository.

[End-to-end transport v1](e2e-transport.md) specifies the independent network,
device trust, direct sessions, encrypted delivery and Dispatch boundary.
Use the linked wire schema and test vectors together with the product contract.

[Android and desktop sync implementation plan](sync-implementation-plan.md)
tracks branch integration, delivery dependencies, acceptance and rollback.

[System Prompts, Skills, saved Memory and Active Memory](sync-libraries.md)
defines an independent two-device library profile. It owns category consent,
CRDT state, persistence, projection and [logical join cases](sync-library-cases.json).
Existing pairs start with all categories off. See the [implementation and
qualification record](sync-library-implementation.md).

## Notifications and Remote settings

Place Notifications under Responses. Use the Android Local chats and Tasks rows
and the existing independent, default-on preferences. Notify for local approvals,
questions and completed responses, plus task and loop activity. Retain the origin
of each prompt at admission, including nonblocking questions. Opening that chat,
resolving its prompt or disabling its category clears the corresponding alert.
Keep voice calls and visible chats quiet. Native alerts contain generic labels only.
There is no Desktop Remote notification category.

Remote uses the device icon and the regular full-width settings groups. Show the
connected agent count in the row title. List the individual agents in its dialog.
Refresh, Restart, Stop and Start each use the full width of the status row. The Filo
pairing dialog shares Device Sync's QR presentation but carries the existing Filo
access token. Only show it on demand, clear on exit or after one minute and
explain that hiding the code does not revoke access. Keep manual entry available.

## Filo Remote session acceptance (2026-12-26)

Make Agora Desktop the most complete native Remote integration. Users select it
in the Filo installer and confirm once. The installed integration attaches to
the already running desktop and its existing conversations. Preserve normal
launch, local controls, execution ownership, settings and session data through
install, update, reconnect and removal. Desktop remains usable without Filo.

Select each CLI harness once. Desktop, SSH, RDP and elevated logins under the
selected OS account share the same choice and preserve native approvals.
Collapse legacy Windows transport aliases in discovery, status and upgrades.
Keep the separate DeepSeek service choice because that service runs as a
different principal.

Snapshot the exact pending shell invocation before waiting for a decision.
Remote Write, Edit, multiple replacements and command cards carry the same path,
content, ordered edits, working directory and permission flags used locally.
Only send display fields in the session page. Notification summaries omit the
arguments. An unsupported or large payload keeps the native prompt. Never
accept a decision for a different turn or a later prompt on the same server.

Reuse the desktop runtime, its native state and action guards. Expose operations
through the common Filo capabilities and session protocol so Android can use
the normal Remote UI, including supported buttons below each model response.
Keep this separate from Sync Chat consent and ownership. Validate both directions
in a real current desktop session. Include streaming, tool use, interactions,
message actions, model controls, cancellation and reconnection. Distinguish
native tests from fixture coverage and document gaps before claiming parity.

Remote Message Info uses the native model display label and the same stored
per-message counts and generation duration as the local dialog. Send the
allowlisted counters once on the last part of the visible model message. Keep
missing cache and timing information absent. Never export provider responses,
configuration or a conversation-level estimate as message usage.

The Remote composer reads the same per-model controls, per-conversation switches,
generation overrides and defaults as the native composer. Read tool names,
descriptions, availability and token costs only on demand. Never project endpoint
options, credentials, system prompt text or tool schemas. Validate control changes
against the still-selected model and feature availability inside the conversation
mailbox. Keep disabled groups unknown to the phone. Save the six advanced fields
together only while idle. Draft choices take effect on the first request and are
stored only with the admitted conversation. Publish context parts and the Compact
reserve policy from one native estimate, including while reusing a running sample.

For a selected terminal Compact marker, expose only the existing message
actions for regeneration and deletion. Regeneration on this row means
Recompact with the saved Compact options and the exact replacement target.
Deletion removes only the marker. Check the grant revision and connection
again in the idle mailbox before either mutation. Do not offer branch actions.

The Filo session list filters before taking each 50-row page and building its
status list. Omit blank titles, titles equal to the session ID and exact New
Chat labels in every desktop language. Ignore extra whitespace and casing
when comparing labels. Keep meaningful titles such as “New Chat design”.
Show a named session with a visible message, including attachment-only input,
or an active run that has advanced its checkpoint or pass. Hidden tool
protocol rows alone do not qualify. Keep original titles, local history,
direct page and status requests, and subagent navigation intact.

Idle subagent message actions use the selected child graph and mailbox. A parent's
automatic delivery acknowledgement must preserve issued action revisions. Changes to
the selected path, content or settings invalidate them. Return the selected native
anchor for sibling switches, including branches with later tool or reply rows.

The queue follows Compose ComposerStatusColumn. Key the stack by ordered message
IDs, keep the rows at full height against the composer and cross-fade old and new
stacks in 140 ms out and 180 ms in. Resize over 220 ms with FastOutSlowIn, retarget
from the current height on interruption and snap size only under reduced motion.
Expose attachment counts, never paths, in queued summaries.

## Source size

Keep each handwritten C# and AXAML file, including tests, at or below 800 physical
lines. Split by responsibility before reaching the limit. Keep useful comments
and formatting. Blank lines count. CRLF, LF and CR each count as one line ending.

`Directory.Build.targets` runs `VerifySourceSize` during normal builds for each
project. Output, generated and vendored directories are excluded. There are no
per-file allowances. Run `dotnet msbuild AgoraDesktop.slnx -t:VerifySourceSize`
to check the whole solution without compiling. Error `AGORA800` identifies the
file, line 801 and total line count.

## Active Delivery Goal

The owner's current goal is a complete, runnable Windows-first Agora agent runtime,
not completion of another isolated component. P1-P8 and later checkpoints are
progress evidence only. Do not mark the overall task complete or voluntarily stop
at a checkpoint while authorized in-scope work remains. Continue implementation,
integration, verification and repairs until the full acceptance criteria below
are met, the owner pauses, or a concrete blocker needs an owner decision.

- Connect real Provider execution, context/configuration compilation, streaming
  checkpoints and durable message graphs to the Avalonia application. Verify Send,
  Stop, branch/history selection, reopening and restart recovery end to end.
- Complete cloud Provider protocols/settings/retry behavior, actual multi-pass tool
  execution and committed continuation, FIFO guidance and Compact.
- Include ordinary-user Windows Shell and owned jobs with the existing confirmation
  semantics, remote Conch, MCP, Memory/Skills, ask_user, Task/Loop and tray/Exit
  lifecycle. Never auto-elevate or auto-enable imported execution/automation.
- Implement safe Android .agora import/export, explicitly reporting unsupported
  content and preserving data that can safely round-trip. Local models/RAG remain
  excluded; complete delivery does not require Linux/macOS qualification.
- Test production owners with synthetic databases and controlled local protocol
  servers, retain existing regression tests, and pass fresh Release test/build
  gates. Verify the real integrated Windows app separately from compilation.
  Real Provider/MCP/Conch acceptance still requires precise target/credential
  authorization; unavailable authorized evidence is a blocker, not a fabricated pass.

The 23:38 directive authorizes continuing the already requested full-runtime work;
older per-package stops and P8-only implementation exclusions describe historical
package scope, not a requirement to stop after each component. Use one concise
integration plan, risk-based checkpoints and the existing canonical task log.
Ask for materially new product/security decisions or external authorization, not
routine continuation. No Git mutation, secret access, paid calls, real-device
operation, global installation, deployment or publishing follows from this goal.
The owner selected `%LOCALAPPDATA%\AgoraDesktop` on 2026-10-16 as the Windows
application-data root for durable conversations/settings. Resolve it through the
OS LocalApplicationData folder, not the repository working directory. Tests use
explicit task-private roots; never discover existing credentials or user data.
Earlier phase descriptions below remain historical where superseded here.

## Product Direction

- Use C# and Avalonia for AgoraDesktop. Web work is deferred.
- Deliver and verify Windows first. Keep application and future runtime business
  logic independent of Windows APIs so other desktop targets remain possible.
- Follow Agora's existing built-in WebUI specifications for the eventual chat UI;
  do not invent a replacement interaction design.
- Prioritize the runtime kernel after the initial project scaffold.
- Exclude local model execution and RAG for now.
- Include compatibility with Android `.agora` import/export in the future kernel
  scope. This scaffold does not implement that capability or settle handling of
  unsupported portable data.

## Current Phase

The approved phase establishes one C# application targeting `net10.0`, with
Avalonia packages pinned to `12.1.2`, and one solution. Its deliverable is an
empty window that builds and starts on Windows, plus Git initialization.

This phase does not create a shared kernel project or Web frontend, introduce
runtime state owners, add persistence or Providers, implement archive transport,
or qualify Linux/macOS. Git initialization does not authorize staging, commits,
remotes, push, publication, or deployment.

## Ownership

- `Program` configures Avalonia platform detection and the desktop lifetime.
- `App` loads the application theme and creates its single main window.
- At the shell milestone, the main window was empty. The current window owns
  presentation and routes feature actions. The runtime owns execution and persistence.

Do not introduce runtime architecture or new product behavior without a concrete
approved phase. Keep future runtime ownership outside presentation types.

## References for Future Phases

The sibling Android checkout is currently `../Agora`. Read its contract registry
at `development/README.md` and all applicable contracts before planning a port.
The relevant starting references are `development/application-ui.md` (WebUI),
`development/message-generation.md` (runtime), and `development/import-export.md`
(archive compatibility). Those references guide future approved work; this file
does not duplicate their detailed rules or claim that desktop parity exists.

## Verification

For this scaffold, restore the declared NuGet packages, build the solution in
Release, and perform a Windows startup smoke check. Inspect the compiled window
and process state separately from compilation. No Android build or deployment is
required because this project does not modify the Android application.

Future behavior changes require focused tests of the actual production owner.
A successful scaffold build is not evidence of runtime or archive correctness.

## Owner Direction Amendment: UI Then Kernel

On 2026-10-15, after completing the initial scaffold, the owner requested an
approximate UI skeleton first, followed by a C# rewrite of the Agora runtime and
migration of valuable existing tests. This sequence supersedes the earlier
kernel-first priority, not the completed scaffold acceptance evidence.

Reference both the existing Compose and WebUI code. WebUI specifies the desired
layout and visual behavior explicitly; reproduce those rules in Avalonia rather
than depending on Compose built-in component styles or inventing a new design.

Test migration must preserve meaningful behavior checks against the C# production
owners, especially deterministic transitions, exact identity, cancellation and
durable settlement, recovery, graph integrity and archive compatibility. Existing
Android-specific source-shape tests are not proof of C# runtime behavior.

The UI skeleton's exact included surfaces and the complete kernel capability and
platform-integration boundary still require confirmation and concrete scoped Plan
Approval. This amendment records product intent only; it does not approve source
edits, new architecture, package installation, Git mutations or deployment.
The prior exclusions of local-model execution and RAG and the requirement for
`.agora` compatibility remain unchanged.
## Approved UI Preview Phase (P1)

The owner explicitly approved P1 on 2026-10-15. The previous empty-window phase
is complete; its ownership description above is historical, superseded here.

- `MainWindow.axaml(.cs)` owns the preview layout, selected sample, local search,
  responsive drawer and in-memory per-preview drafts. It has no runtime owner.
- `PreviewFixtures.cs` exclusively owns immutable sample conversations/messages;
  they are not runtime entities and must not become an alternate runtime store.
- `PreviewStyles.axaml` owns explicit WebUI-derived light/dark roles and control
  geometry. `App.axaml` includes it after the base Avalonia theme.
- Terminal sample bodies are selectable. Static headings, lists, code and
  tool/thinking summaries demonstrate layout only, not complete Markdown,
  streaming, tool execution or message-graph behavior.
- Above 960 logical pixels, an open drawer reserves up to 360 pixels beside chat.
  At and below 960 it is modal, with a scrim, disabled background input and
  Escape/dismissal focus return. All preview state is discarded at process exit.
- Send, model selection, attachments and other runtime-dependent commands stay
  disabled. No shell, network, durable user data or archive work is admitted.
- Validate the Release build and real Windows window at 1280x800, 800x700 and
  480x720, plus the 960/961 boundary, light/dark roles, search, selection, empty
  state, draft isolation, keyboard focus and disabled commands. Do not claim
  full WebUI parity, complete accessibility or Linux/macOS qualification.

P1 does not authorize the kernel, new dependencies, Git mutation or deployment.

## Confirmed Preview And Kernel Scope

The owner selected the following scope on 2026-10-15. These decisions supersede
the pending-scope wording above, but do not replace scoped implementation approval.

- The first UI phase includes a conversation list and message preview, using
  explicitly isolated demonstration data. Settings and Remote pages are excluded.
- Demo UI must not execute a real Provider, network request, local or remote Shell,
  persistence operation, or import/export. Runtime-dependent commands stay inert
  until a later approved phase supplies their real owners.
- The future C# kernel targets the full cloud agent: Providers and streaming,
  message graph and branches, persistence, Stop/queue/recovery, Compact, tool
  loops, MCP, Conch, Memory/Skills, ask_user, Task/Loop, and `.agora` compatibility.
- The first Shell scope includes a Windows local executor in addition to remote
  Conch. Permission, confirmation and process-lifecycle details must be settled
  before implementing that executor.
- Keep local model execution and RAG excluded. Implement and verify the kernel
  in separately approved bounded phases after the UI skeleton; the UI-preview
  phase does not authorize any runtime implementation.

## Runtime Test Tooling Decision

On 2026-10-15 the owner permitted test-only NuGet dependencies for a separate
xUnit project, with `dotnet test` as its test gate. Test dependencies must not
enter the desktop application's or production runtime's package references.
This decision does not approve a runtime implementation phase; each phase still
requires its own bounded Plan Approval.

## Approved Runtime Recovery Slice (P2)

The owner approved P2 on 2026-10-15. `Agora.Runtime` targets `net10.0` and owns
pure identity validation and orphaned-Run recovery transitions. It has no NuGet,
Avalonia, Windows, database or network dependency. The UI preview remains separate.

- `RuntimeIdentity` values preserve exact conversation, owner token, Run, pass and
  effect identity. Constructor validation cannot be bypassed by record updates.
- `RuntimeProtocol` owns immutable Idle/Recovering states, recovery commands and
  effects, and structural transition equality over ordered effects.
- `ConversationRuntimeReducer` is the sole pure transition owner for this slice.
  A supplied live snapshot emits one identified recovery effect, never resumes a
  Provider, and returns Idle only after exact durable success is reported.
- Recovery failure retains ownership and reports once; stale or duplicate input
  is rejected without new effects or changing the state. Snapshot admission is
  explicit and owner-local; this slice performs no startup enumeration or I/O.
- `Agora.Runtime.Tests` exercises production types directly with xUnit. Test-only
  packages do not flow into runtime or desktop dependencies. Run
  `dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj --configuration Release --no-restore`
  after solution restore, then build the complete solution in Release.

This phase implements effect descriptions, not database recovery. Send, Stop,
queue, natural finalization, Provider/tool execution, mailbox, persistence, Shell,
MCP/Conch, Memory/Skills, ask_user, Task/Loop, Compact and `.agora` remain future
separately approved slices. No UI runtime connection, Git mutation or deployment
is included. Passing these tests is not proof of a working complete agent.

## Approved Send Admission Slice (P3)

The owner approved P3 on 2026-10-15. It extends the same pure protocol and reducer;
no new execution service, dependency or UI binding is introduced.

- `Preparing` owns an unbound process slot and one exact proposed input effect.
  `InputPersisted` alone binds that accepted input to `Active`; effects describe
  decisions and never execute a transaction, Provider or queue operation.
- `AcquireSlot` and `BindRun` preserve exact ownership, duplicate rejection and
  monotonic pass binding. A prepared input cannot be bypassed by `BindRun`.
- Pending guidance precedes a newer idle Send. Guidance for occupied states uses
  the current owner's identity; direct-only sends report busy and unbound active
  sends wait for release. Actual FIFO ownership and persistence remain deferred.
- Input failure is reported once without releasing the slot. Exact launch
  abandonment or execution settlement of an unbound owner emits one release.
  A bound Run stays occupied after execution settlement; a later approved terminal
  slice must supply its durable settlement barrier.
- Tests directly migrate the non-Stop admission cases and add stale-component,
  duplicate, invalid-construction, non-mutation and supported-sequence replay
  checks. P2 recovery behavior remains covered by the existing tests.

Stop, Stop-before-bind/late durable results, natural finalization and the original
complete Send-to-Stop determinism test remain separately approved future work.
This is not durable Send admission or a usable agent. No package change, Git
mutation, Android edit, deployment or external execution is included in P3.

## Approved Stop Slice (P4)

The owner approved P4 on 2026-10-15, including two explicitly disclosed identity
and failure-latch corrections to the Android reference behavior.

- The existing reducer owns `Stopping`, identified cancellation/terminal effects
  and both execution/persistence barriers. Release occurs once, only after both
  settle. Effects describe work; this phase neither cancels a process nor writes
  a database. Stopping Send waits for release; direct-only Send reports busy.
- Stop during `Preparing` retains that exact original input effect in `Stopping`.
  A late `InputPersisted` must match every component; `BindRun` cannot bypass it.
  Generic unbound slot binding remains separate inside the same reducer. Late
  adoption emits one deterministic Stop finalization and never starts a Provider.
- Failed persistence retains ownership and reports once. A later explicit Stop
  may reissue the same finalization only while that exact failure is unresolved.
  Exact success clears the failure flag; an already-settled persistence barrier
  never reissues work while waiting for execution. Duplicates/stale results emit
  nothing and cannot release another owner.
- Tests migrate Stop behavior, remaining pre-bind admission races and the full
  original Send-to-Stop deterministic replay, plus exact-input and retry guards.

P4 excludes natural finalization, executors, persistence transactions, mailbox
concurrency, Provider/tools, UI integration and archive compatibility. Existing
runtime/test commands remain the acceptance gates. No new packages, Git changes,
Android edits or deployment are included.

## Complete Runtime Delivery Requirement

On 2026-10-15 the owner requested complete runtime migration, not a reducer-only
milestone. Full delivery includes binding the real runtime to the Avalonia UI and
verifying actual Send, streaming, tools, Stop, restart recovery and archive round
trips. P2-P4 remain completed partial slices, never full-runtime acceptance.

- Retain the full cloud-agent scope above; local models and RAG remain excluded.
- Necessary pinned production NuGet dependencies and restore are permitted inside
  explicitly approved bounded phases. No global installs, toolchain changes or
  implicit Avalonia upgrades follow from this decision.
- Reuse the existing Shell confirmation interaction and configuration semantics:
  enabled confirmation asks the user; disabled confirmation automatically accepts.
  Do not impose an unconditional per-command prompt or silently enable execution.
  Local background process ownership must be settled before its execution phase.
- Closing the window keeps the process in the tray. Explicit Exit cancels local
  foreground and background jobs. Do not install a service or enable autostart.
  Preserve task definitions; do not replay old Runs or automatically catch up
  offline tasks. Desktop exit never automatically kills remote Conch jobs.
- Unsupported Android/local-model/RAG configuration is not executed. Retain data
  that can safely round-trip and report unsupported content explicitly; never
  silently discard it or auto-enable imported automation, Shell or secrets.

Completion requires real integrated workflows and migration tests. Each bounded
implementation phase still needs explicit Plan Approval; these product decisions
do not authorize Git changes, deployment, secret access or live paid API calls.

### Shell Ownership And Verification

The owner also confirmed that local execution uses the current ordinary user and
never elevates automatically. Wait expiry retains the same job; Run Stop cancels
foreground jobs still owned by it. Explicit background jobs are independent and
remain inspectable/stoppable through job APIs. App Exit ends local jobs but does
not automatically stop remote Conch jobs. Confirmation uses the existing switch,
authorization dialog and per-session server trust, not an unconditional prompt.

Implement and qualify network protocols using controlled local test servers and
synthetic credentials first. Real Provider/MCP/Conch verification requires separate
authorization for the precise target and credentials; never read existing keys or
make paid/live-device requests merely because runtime migration is requested.

## Approved Pure Lifecycle Completion (P5)

The owner approved P5a-P5c as one work package with independent checkpoint gates.
This completes pure lifecycle contracts only, not the complete-runtime delivery.

P5a adds natural finalization with exact terminal identity and two barriers.
Persistence failure retains ownership and reports once; success clears failure.
The first accepted terminal owner excludes competing Stop/finalization, except
that unresolved natural persistence failure permits explicit Stop recovery.
Known execution settlement never regresses when entering either terminal state.
Finalizing sends wait for release or report direct-only busy.

P5b adds identified Provider pass admission/results without networking. P5c adds
identified tool execution/commit phases; only exact successful commit may emit a
continuation. Provider/tool phases exclude each other, reject stale/late results
and prevent binding around outstanding work. Tests target the production reducer.
No execution service, database, new dependency, UI binding or external call is
included. Each checkpoint must pass the full runtime tests and Release build.

### Provider Pass Gate (P5b)

`Active.ProviderPhase` is null when no pass is outstanding, otherwise it holds
one exact immutable effect identity matching the bound Run. Only an unsettled
Active owner may authorize it. Exact completion clears it and emits its outcome
once; stale, duplicate and terminal-state results cannot start more work.
Binding cannot skip an outstanding pass. Recording execution settlement retains
the phase identity until terminalization; it never fabricates a quiescent owner.
This gate describes authorization/results only, not HTTP, streams or retries.

### Tool Round Gate (P5c)

`Active.ToolPhase` owns None, Executing or Committing with exact batch/commit
identities. Provider and tool phases cannot overlap or be skipped by binding.
Batch and commit effect names derive deterministically from the source identity.
Only an exact successful commit emits one continuation; failure retains ownership
and reports once, with no automatic retry. Terminal states and settled execution
reject late callbacks. This gate does not execute tools or persist results.

## Approved Durable Storage Package (P6)

The owner approved P6a-P6d on 2026-10-15 as consecutive bounded checkpoints.
`Agora.Storage` owns real SQLite graph/lifecycle transactions through one
`SqliteConversationStore`, not process scheduling or a second runtime reducer.
It references package-free `Agora.Runtime` and pins Microsoft.Data.Sqlite 10.0.13.

- P6a establishes versioned schema, immutable records and consistent snapshots.
- P6b admits fresh conversation/Run/message graphs atomically, retaining model,
  branch, recency and unknown JSON metadata. Reused identities never restart work.
- P6c commits tool rounds before continuation and checkpoints existing rows only.
- P6d terminalizes and recovers an explicitly supplied conversation/snapshot;
  startup enumeration and restarting orphaned work remain forbidden.
- Caller supplies the database path. Unknown versions/corrupt schema fail closed;
  never rebuild or discard existing data. Only synthetic task-private test data
  may be created during this package. No production path or secrets are read.
- Each checkpoint requires real file SQLite tests, scoped review and zero-error,
  zero-warning Release build. No UI, external executor, archive, Git mutation or
  deployment is included; full runtime delivery remains incomplete.

P6b `AdmitGraph` validates fresh pass-zero identity, graph parents and expected
branch selections inside an immediate write transaction. It never replaces
existing IDs. Conversation creation, model preference, recency/data-change,
messages and branch selections either all commit or all roll back. `FindRun`
returns only the exact conversation/Run for later commit reconciliation.

P6c tool commits require complete paired call/result metadata, exact Run/pass
and deterministic assigned sequences. Complete exact row replay is read-only,
including after terminalization; partial/conflicting replay rejects. Checkpoints
merge declared mutable fields only, retain unknown metadata and never upsert.
Process owner/effect fencing remains the reducer/executor responsibility; SQLite
validates durable conversation/Run/pass and row ownership, not ephemeral tokens.

P6d terminal writes update declared model checkpoints and the Run atomically.
Exact terminal replay is read-only; conflicting terminal or late streaming writes
reject. Stop/recovery preserve completed content, unknown fields and independent
background tool metadata. Recovery requires an explicit exact live snapshot and
caller-proven absence of the process lease; it never enumerates or starts work.

## Approved Process Execution Package (P7)

The owner approved P7a-P7d on 2026-10-15 with independent review/test/build gates.
`Agora.Execution` references the existing Runtime and Storage without new packages.
`RuntimeHost` owns the process-scoped registry; `ConversationRuntime` owns one
bounded mailbox and its accepted execution resources per conversation. Only the
existing reducer decides lifecycle transitions; no duplicate lifecycle owner.

P7a serializes commands, exact cancellation rollback and session lifetime. P7b
connects direct-only Send to real graph admission, worker launch and terminal
transactions. P7c integrates actual owned-worker Stop and late/uncertain commit
reconciliation. P7d orders checkpoint cutoff/drain, selected-owner recovery and
shutdown. Accepted effects survive cancellation of a caller's wait; no worker
starts before durable commit and exact bind. Both barriers precede slot release.

The worker delegate is the production execution boundary for later Providers,
not a shipped fake Provider. Tests use controlled workers and task-private SQLite.
This package excludes FIFO, real Provider/tool protocols, platform jobs, UI,
automation, archives, credentials, Android changes, Git mutation and deployment.
The preview remains isolated and the complete-runtime goal remains unfinished.

P7b freezes admission parameters and creates fresh Run/message IDs per direct
Send. Accepted input commits through P6 before exact binding and worker start.
Worker failures terminalize as Failed; terminal persistence failure retains the
Finalizing owner and reports unsuccessful persistence rather than releasing it.
Execution handles complete only after the execution and durable results settle.

P7c applies the mailbox Stop cutoff before synchronously marking its owned token
cancelled; callbacks run asynchronously. Pre-bind Stop retains the admission
obligation until exact proposed-Run reconciliation, then stops committed input
without worker launch. Only an acknowledged terminal failure permits explicit
Stop retry; duplicates and old caller cancellation cannot acquire another owner.

P7d accepts ordered worker checkpoints only for the exact active execution.
Terminal transitions close admission to that writer and drain accepted writes
before SQLite finalization. Recovery requires an explicit snapshot and no live
execution/admission/persistence lease. Host shutdown rejects new external work,
cancels owned execution and awaits accepted internal results before mailbox close.
Failed durable settlement is reported and remains recoverable on explicit reopen;
shutdown never silently retries a previously failed terminal effect.

## Approved Chat Transport Package (P8)

P8 adds a BCL-only `Agora.Providers` component for one caller-compiled OpenAI Chat
request, separate from Runtime, Storage, Execution and the preview UI. It owns
wire I/O, semantic events and protocol terminal proof, not generation lifecycle.
P8a provides immutable JSON snapshots, HTTP API-error details independent of
Content-Type and incremental UTF-8 SSE framing. The caller retains stream ownership;
EOF without a blank line discards a pending SSE event. Cancellation is propagated.
P8b's Chat decoder owns answer/returned reasoning, tool creation/snapshots, usage,
opaque metadata and exactly one terminal outcome. EOF is not terminal proof; token
caps and open calls cannot produce ready tools. Malformed completed calls use the
reserved nonexecuting diagnostic name, retaining stream identity and metadata.
P8c freezes caller-compiled JSON and explicit endpoint/authentication, validates
required structure/unique identities/paired tool history before HTTP and sends the
same raw payload bytes. Unknown fields are retained; no settings/context compiler
or model-family mapping is implemented at this boundary.
P8d uses caller-owned HttpClient with ResponseHeadersRead for one POST, disposes
its own request/response/body on completion, cancellation and consumer exit, and
never retries or changes protocol/fields. finish_reason starts one one-second
optional usage/DONE deadline; EOF without terminal proof is an error. API errors
are extracted independently of Content-Type, network/parse failures stay distinct,
and caller cancellation propagates instead of becoming a failed completion.
Verification uses synthetic loopback requests only. Real-provider semantics and
field effectiveness, retries, other protocols, tool execution and runtime/UI
integration remain outside P8; complete-runtime delivery remains unfinished.

## Generation And Paging Integration

The integrated composer exposes the WebUI six-parameter Advanced Settings editor.
Context Window, Temperature, Max Tokens, Top P, Frequency Penalty and Presence
Penalty are nullable per-conversation overrides. New Chat values remain drafts
until conversation admission. Reset edits only the six draft values; Save commits
them through the idle mailbox/storage gate. Cancel, Escape and outside dismissal
never save. Tool preferences and unknown conversation metadata are preserved.

The context budget defaults to262144 tokens; legacy values1-100 migrate by1024,
and positive values clamp to4096-1048576. Requests retain a contiguous suffix with
the newest USER anchor and complete tool rounds even if that legal minimum exceeds
the soft estimate. Canonical usage and automatic Compact use the untrimmed selected
history. Desktop follows Compose for the selected model, using the embedded
o200k_base vocabulary as a local approximation for remote text, model-specific
image and framing costs, and a ten percent ceiling margin for history and fixed
inputs separately. The title, automatic Compact, capacity checks and soft trim
share this estimator. Count completed tool rounds once in both active and idle
states. Historical peer calls with a valid linked result are inert protocol
history. Incomplete or incompatible calls remain readable archived text.
Only transmitted images count, with a 1024-token fallback for unknown dimensions.
Never price serialized image bytes or JSON escaping as prompt text. Local tool
availability, the selected branch, prompt and media settings can differ by device.

Portable default generation parameters are validated and applied through the same
runtime settings owner. Settings Replace clears missing portable defaults; export
captures the effective local values. Imported execution switches remain disabled.
Unsupported portable connections are still retained without activation.

Paging waits for existing Markdown/layout settlement and shows a paint-only edge
indicator with180ms linear opacity,32px spinner and56px slot. It never adds list
height or a minimum loading delay. Reversing input invalidates the pending edge;
late settlement cannot mount a canceled page. Hidden progress clocks are paused.
These local integration checks do not qualify real remote endpoints, physical OS
input, math rendering or complete Settings parity.

## Native Media Draft Integration

The Files picker classifies images, PDF documents, supported video containers and
ordinary text files. PDF/video sources are privately staged before inspection.
PDF renders every page with a1536px long edge, starts with the first five selected,
and permits any nonempty page selection including Select All. The editor uses the
WebUI three-column grid,320px page viewport and20px themed checkboxes. Page preview
retains the exact editor and its unsaved selection beneath the full-screen viewer.
Video selection supports a frame count or a seconds interval; extraction completes
before Send. Cancel, Escape and outside dismissal remove the selecting attachment.

Native preparation uses installed pdfinfo/pdftoppm and ffprobe/ffmpeg utilities,
without a shell, privilege elevation, package installation or network protocols.
Missing utilities and malformed media become retryable import failures. Sources
and individual artifacts are bounded to20MiB, prepared output to512MiB, preparation
to two minutes, with32MiB free-space checks. No utility is bundled or downloaded.
Send reads only prepared artifacts, preserves attachment/page occurrence order and
records PDF selection or video duration/frame/interval metadata. Selecting media
cannot be silently sent or discarded. Exit cancellation preserves processing;
reopen remains dormant until its owner is explicitly opened.

Synthetic tests cover installed utilities, loopback image requests, source removal,
reopen, malformed media, playlist network refusal and byte-exact video source/frame
restoration through Send, Fork and an archive round trip after deleting the source
root. Windows editor rendering/input is separately checked. The muted selection
preview decodes its first frame without autoplay. Full draft/message previews play
original owned video sources through FFmpeg BGRA frames composed inside Avalonia,
with play/pause, position seeking, end/replay and owned-process cleanup. Playback
uses a bounded640x360 decode surface; source media is not rewritten. Audio streams
use bounded40ms Windows PCM buffers. Missing audio output is reported by the mute
control and video remains playable. Physical audio output is not qualified in the
current remote Windows session (waveOutOpen returns2); physical OS input and real
remote endpoints also remain unqualified.

## Engineering checks

Run `./development/verify-baseline.ps1 -AndroidRoot ../Agora -WindowsUi` from PowerShell with
.NET 10. The optional sibling parameter compares provider fixtures and embedded WebUI assets.
Omit the UI switch without a Windows desktop. UI fixtures run actual Avalonia windows with
private profiles. The package-platform builds and native Linux desktop checks are separate.
For cross-client changes, run `verify-sync-graph.ps1`, `verify-archives.ps1` and
`verify-peer-sync.ps1` with the same Android root, sequentially. The peer test uses loopback.
Inspect skipped tests. Real key stores and external integrations require separate authorization.

`dotnet run --project development/Architecture -c Release` checks project references and
aggregates C# partial declarations by namespace, containing type and generic arity.
The report includes fields, public members, methods and declaration spans for types over
800 lines. It also counts potential writes across partial files, direct runtime subscriptions,
blocking calls, empty broad catches and window access to Store and Host. These are syntax
checks. Aliased receivers and indirect calls require review. Confirm both release platforms
because the syntax scan uses default preprocessor symbols. To lower a limit after an extraction,
use `-- --propose <separate-path>`, inspect the diff, and commit only reviewed reductions.

## Desktop Backup Default

Automatic backup and deletion are independent local opt-ins. The count defaults to 3,
preserves positive existing values, and offers 1, 2, 3, 7, 14, 30 or a positive 32-bit custom
count. Cancel never writes. Frequency and content are independent. BackupSettingsSection owns
transient state. DesktopBackupScheduler serializes scheduled and explicit exports and drains on
exit. Reconfiguration invalidates pending timestamp writes and cleanup from the previous revision.

With deletion enabled, only complete exports recorded by this installation in the current
directory are eligible for reuse or pruning. Keep the newest N by publication order. Check the
new and old file metadata again before removing a copy. Missing media or settings, stale ledger
entries and reparse points prevent unsafe reuse or cleanup. The local receipt contains filename,
length and write time. It is a guard against accidental replacement, not a content signature.
Unknown, historical and manual archives remain untouched. A directory change starts fresh.
An unusable incremental baseline rebuilt completely is eligible. A partial export is not.

On 2026-10-17 the owner selected automatic backup off by default on desktop.
A missing local preference must resolve to disabled. Do not inherit Android's
on-by-default behavior, schedule backup work, choose a destination, or create
backup files merely because the desktop app starts. Manual `.agora` export remains
available independently. Automatic backup requires explicit local opt-in; archive
import must not enable it or restore its schedule, destination or retention.

The owner approved the pinned production dependency `SharpZipLib 1.4.2` on
2026-10-17 for disk-backed incremental `.agora` archive assembly. This approval
covers its project reference and normal restore, not other packages or upgrades.
The default destination remains undecided. Automatic backup remains default-off;
this does not remove the optional backup feature from the overall runtime scope.

## Desktop Settings Reference Exception

See [Settings, account and tool ownership](desktop-settings.md) for editor lifetimes,
concurrent saves, provider identity, credential handling and focused regression suites.

On 2026-10-17 the owner approved a Settings-only exception to the WebUI reference
rule: port the existing `settings-ui-ux.md` contract and Android Settings page
structure. Chat continues to use WebUI components and CSS as its sole UI authority.
Desktop Settings share the collapsing title scaffold, category/row structure and
guarded page transitions. Immediate preferences have no Save action. Explicit-save
subdialogs retain drafts until confirmation. The backup directory is chosen locally
before enabling; cancelling the picker cannot enable backup or select a default.

On 2026-10-17 at18:56 the owner additionally approved Android's Visualize Context
Rollout as one narrow chat exception. Apply0.38 alpha to out-of-context message
content with Android's240ms fade,including assistant tool content and actions.
User hover controls remain outside the bubble's fade;user branch controls follow
its context opacity. Action availability is unchanged. Membership
comes from the ordinary request compiler and its budget/Compact boundary. Until a
current projection is ready,do not dim messages. All other chat remains WebUI-owned.

Generation Settings ports Android's nullable parameter sliders, default Thinking
switch/effort/budget controls and default Service Tier. Gestures provide feedback
before publishing; Reset clears only its one parameter. Thinking and budget
expansions use the shared 400ms reveal. Preferences feed the existing configuration
compiler before the immutable Run snapshot, including tool continuations. Explicit
native request options remain authoritative over global defaults. Only Responses
uses service tier; custom relays retain all five choices, while the official host
uses the existing model support table. No model-discovery request is implied.
Thinking-only off and protocol N/A semantics follow `../Agora/development/provider-output.md`
where the current Android implementation disagrees. Tests use isolated data and
loopback endpoints; pure official-host mapping tests never contact those hosts.

System Prompts Settings ports Android's catalog radio selection, More actions,
Blank/Default creation, duplicate-as-draft and explicit-save three-tab template
editor. Text and variable items retain order and per-item identity; message tabs
contain exactly one protected Prompt marker. Preview uses synthetic example values,
not user memory or a Provider request. Saving transforms the current Settings
catalog atomically, preserves unrelated prompts/fields and rejects a stale target.
Deleting the global default chooses the first remaining prompt in the same write;
conversation references are not rewritten. Unsaved editor navigation asks before
discard; no field change or dismissal writes. Existing templates/archives and the
ordinary per-request compiler remain the only execution path. The built-in template
is an explicit draft choice, not a startup mutation of existing user settings.

Appearance Settings uses the same scaffold/groups and immediate preferences for
Theme Mode, AMOLED, all eight presets/four styles, Blur, Reduced Motion, streaming
follow, code wrapping and tool/thinking/group display. The 64 static palette sets
come from Android's cached MaterialKolor 4.1.1 at contrast zero; no Java runtime or
new package is required by the shipped app. Every WebUI tonal/alpha role is derived
from the effective palette. AMOLED changes only the base endpoint, leaving content
and container roles intact. Explicit theme follows the window; Follow Device uses
Avalonia's platform theme. Startup and successful Settings import apply these values.
Code wrapping belongs to MarkdownView and follow belongs to MessageScrollController; toggles
do not mutate message content or create a second scroll owner. Android dynamic color,
haptics and custom font activation are not yet desktop-qualified and are not
presented as working controls. Their portable data remains safely retained.

## Desktop Mathematics And Imported Providers

See [Desktop chat parity](desktop-parity.md) for the current rendering, history projection,
interactive preview and verification rules.

The owner approved `CSharpMath.Avalonia 1.0.0-pre.2` on 2026-10-17, with the existing
Avalonia `12.1.2` unchanged. `MarkdownMathSyntax` extends the shared Markdig pipeline;
`DesktopFormula` adapts the package's TeX layout and themed drawing. Ordinary,
Thought and Compact Markdown use this same graph through streaming and settlement.
Explicit `\(...\)`, `\[...\]` and `$$...$$` formulas preserve their exact original
source, including delimiters and multiline text, for native selection/Copy.
Unsupported or incomplete formulas remain readable source. Single-dollar parsing
is default-off and flows through the existing Appearance/settings archive owner;
its immediate toggle refreshes existing views without changing message content.
Formula-bearing text uses natural line metrics so embedded formulas and nearby
prose are not clipped to fixed prose line heights. Display formulas are centered in a
message-width horizontal viewport. Wide formulas start at the left scroll edge. Local actual-window acceptance
covers fractions, powers, pmatrix, dark-theme foreground, narrow scrolling, source
copy, following-prose search and streaming continuity; it does not qualify every
LaTeX command, oversized-formula performance or exact font equivalence.

`DesktopProviderCatalog` projects portable provider and model metadata into read-only
connection suggestions. It does not discover models, read credentials, make network
requests or activate imported execution. A new custom connection starts with a
blank draft. A built-in starts with its catalog defaults. Keep an imported selection
independent of the prior connection's credentials and reject unavailable presets.
Durable model identity stays distinct from `ApiModel`, which owns the request's
wire model and family selection. The settings file stores key names and identifiers.
The provider editor saves secrets through the configured vault. The desktop composition root
selects the platform vault, while an isolated runtime defaults to an in-memory vault.
Loopback and actual-window tests exercise this separation with synthetic credentials.

## Approved Stdio MCP Transport

On 2026-10-18 the owner approved ordinary-user stdio MCP and read-only acceptance
with the existing configured Conch MCP executable. Stdio uses the existing MCP
client, registry and tool registration, not a separate agent/tool owner.

- Configuration uses an absolute executable path, separate argument strings, an
  optional absolute working directory, and explicit session environment values.
  No shell wrapping, elevation, package installation or automatic import/activation
  of Claude Code/Codex entries is performed.
- JSON-RPC uses newline-framed UTF-8 stdin/stdout, pending response identities,
  bounded messages, drained stderr and initialization before publishing tools.
- Session environment values are not persisted. Reopened configurations requiring
  environment values cannot connect until the user supplies them again. Only a
  small system-environment allowlist and explicit session values reach the child.
- Cancellation, disable, replacement and application Exit close the owned process.
  A failed in-flight request is not replayed; a later explicit operation may start
  and initialize a fresh session. Existing HTTP/SSE behavior remains supported.

## Desktop Adaptation (Approved 2026-12-09)

On 2026-12-09 the owner approved a desktop adaptation of the Android UI. Chat
components, geometry, copy and motion remain WebUI-owned; the adaptations below
change the container, the system integration and the settings surface only. Each
item is an approved deviation, not a licence to redesign chat interaction.

- **Shell layout.** A persistent left conversation rail replaces the overlay drawer
  above the wide breakpoint, and the reading column stays at the WebUI 824 pt width
  centred in the remaining space. The drawer and its scrim remain the narrow-window
  behaviour. No additional chat surface, media pane or preview pane is introduced.
- **Single window.** The product opens exactly one application window, in the style
  of Codex. Settings, providers, MCP, shell, Conch, automation and data control are
  in-window Settings destinations, not separate native windows. Only the media
  viewer may be a dedicated window, and only while a user views media.
- **Borderless chrome.** The main window is borderless with the Agora icon, a
  draggable title strip, and minimize/maximize/close controls. Native resize edges,
  system menu, snap layouts, DPI scaling and accessibility stay intact; the app
  does not draw over a system caption. Closing hides to the tray as before.
- **Localization.** Android string resources are ported rather than the desktop
  hard-coding English. Untranslated or unsupported locale data stays retained.
- **Material defaults.** Every default Avalonia/Fluent control used by the product
  is themed from the same tonal roles as the WebUI. Fluent chrome must not leak
  through in product surfaces. Shared controls live in `AgoraDesktop/Controls/Material/`.
  Put reusable templates in `MaterialStyles.axaml` and `MaterialVariants.axaml`.
  Pages own their data, labels and actions. Reuse `MaterialPageFade` for desktop
  navigation in either direction and `MaterialBottomSheet` for option sheets.
  The resizable chat detail sheet shares its spring through `MaterialSheetMotion`.
- **No dynamic color.** Windows has no platform dynamic-color source, so the
  Android dynamic-color path is not presented. The 64 static palettes remain the
  appearance authority and dynamic-color data stays safely retained.
- **Packaging.** The product ships as an MSIX package with the Agora identity. No
  deployment, signing or publication is implied by building the package.

## Model defaults, Remote and scheduled tasks (2026-12-29)

- An explicit chat window overrides a saved provider and model value. If neither
  exists, use the Android offline catalog, then the global context setting. Changing
  models recalculates inherited values. Clearing an edit restores inheritance.
  Refresh the files in Agora.Execution/Generation/Context together from the Android
  agora/context resource directory, including licenses and source fingerprints.
  Check every key in ModelContextDefaultsTests after a refresh.
- Show the advanced thinking budget only when the resolved capability supports it.
  A provider may offer different controls for different models.
- Expose View Image results through the existing lazy image-index read after
  verifying the selected branch and the managed original. A non-blocking Ask User
  answer carries askUserReply on its user row so Remote can follow it once.
- Tasks use the Compose split between one-time dates (including year selection
  and typed entry) and recurring month/day choices. The clock follows the system
  time format and honors reduced motion. Run the isolated --task-pickers UI tests
  after changing calendar navigation or clock hand motion.
