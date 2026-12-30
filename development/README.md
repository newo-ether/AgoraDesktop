# Agora Desktop development workflow

## Follow the change from request to verification

Use this route for [people and automated contributors](../CONTRIBUTING.md). Start at step 1 for
every operation. A read-only investigation may go directly from scope and
evidence to step 5. Record the reason when a check is inapplicable.

| Step | Read | Produce |
| --- | --- | --- |
| 1. Establish scope | [Operations and authority](operations.md), [architecture](../ARCHITECTURE.md) | Checkout, current changes, affected paths and state owner. Separate local changes from external effects. |
| 2. Specify behavior | [Feature template](feature-template.md), relevant domain contract, [client parity](cross-client-parity.md), [agent loop](agent-loop-parity.md) | Product goal, examples, failure cases, old data, platform exceptions and observable differences before implementation. |
| 3. Define the interface | [Interface routes](interfaces.md), [extension rules](extension-guide.md), [UI components](ui-components.md) | API and compatibility, event sequence, integration points, resource lifetime and test plan before code. |
| 4. Implement and review | Relevant contracts below and the owning tests | Small independently verifiable changes. Update diagrams, consumers, tests, examples and module guidance together. |
| 5. Verify and hand off | [Required closeout](operations.md#required-closeout-for-every-task) and local checks below | Behavior comparison and regression results, exceptions, remaining risks and exact delivery status. |

If no route fits, create and register the missing contract before adding code.
Update the root architecture in the same change as any new boundary, state
owner, dependency, lifetime or verification route. A task log cannot replace
the maintained contract. Run `./development/verify-docs.ps1` from the root.

## Choose a feature contract

| Change | First read | Where to check |
| --- | --- | --- |
| Process services, permissions or lifecycle | [Runtime composition](runtime-boundaries.md) and [service ownership](runtime-ownership.md) | [Architecture owners](../ARCHITECTURE.md#who-owns-a-change) |
| Send while busy, Stop or queued handoff | [Queue admission](queue-alignment.md) and [mailbox ownership](conversation-ownership.md) | [Shared runtime contracts](interfaces.md#shared-runtime-contracts) |
| Request assembly, provider output or replay | [Provider boundaries](provider-boundaries.md) and [partial-output retry](retry-alignment.md) | [Android reference cases](agent-loop-parity.md#alignment-with-android) |
| Conversation open, schema, graph or sync write | [Explicit-open recovery](open-recovery.md) and [storage boundaries](storage-boundaries.md) | [Storage and external interfaces](interfaces.md#storage-and-external-boundaries) |
| Browser command, history or interaction | [Socket and projection owners](browser-boundaries.md), [existing-chat sync](webui-chat-sync.md) and [long traces](webui-long-traces.md) | [WebUI synchronization](desktop-parity.md#webui-synchronization) |
| Type extraction, window scenario or test fixture | [Partial retirement](partial-retirement.md) and [test ownership](ui-test-boundaries.md) | [Engineering checks](#engineering-checks) |

- [Compact actions](compact-commands.md), [live context](context-presentation.md)
  and [storage reports](storage-presentation.md) show command, presentation and
  storage boundaries with acceptance cases.
- [Native naming](native-ui-naming.md) distinguishes Avalonia controls from
  browser assets. Use the component catalog before adding an API.
- [Replica model](crdt-sync.md), [conversation family](sync-conversation-family.md),
  [library replication](sync-libraries.md) and [transport](e2e-transport.md)
  define the shared data boundaries. Treat implementation plans as supporting
  material. Verify current behavior before relying on an older example.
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

Use the [retirement guide](partial-retirement.md) for existing splits and
[test boundaries](ui-test-boundaries.md) for fixtures. Isolate a policy or
operation with explicit inputs. Consolidate a small, coherent type in one
declaration when initialization order and public signatures can be preserved.

For existing types such as `MainWindow`, `DesktopRuntime` and
`SqliteConversationStore`, keep fixes with the responsible code. Give new
independent behavior to a cohesive owner with narrow inputs. Do not spread
state writes through extension methods or pass the entire runtime to a helper
just to move lines. Review all parts together, including who writes each field,
owns cancellation and commits each transaction. Preserve one authority for
each invariant when extracting behavior. The architecture check pins each partial declaration by type, file and count
and measures aggregate growth. Reviewers must also verify the need for each split.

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

## Integration by feature

| Change | Required contract |
| --- | --- |
| Local jobs and authorization | [Shell ownership](native-integration.md#shell-ownership-and-verification) |
| Branch loading or streaming | [Generation and paging](native-integration.md#generation-and-paging-integration) |
| Attachments or drafts | [Media draft](native-integration.md#native-media-draft-integration) |
| Backup destination or retention | [Backup defaults](native-integration.md#desktop-backup-default) |
| Preferences and editing | [Desktop settings](desktop-settings.md) and [reference choices](native-integration.md#desktop-settings-reference-exception) |
| Markdown or provider import | [Math and providers](native-integration.md#desktop-mathematics-and-imported-providers) and [long native messages](avalonia-long-traces.md) |
| Tool transport | [Stdio MCP](native-integration.md#stdio-mcp-transport) |
| Platform-specific UI | [Desktop adaptation](native-integration.md#desktop-adaptation-approved-2026-12-09) |
| Model choice, Remote or automation | [Defaults and scheduling](native-integration.md#model-defaults-remote-and-scheduled-tasks-2026-12-29) |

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

### Runtime and window changes

Follow [service ownership](runtime-ownership.md), [window lifetimes](voice-drawer-lifetimes.md)
and the [answer media contract](remote-answer-media.md) when editing these paths.

## Choosing a consumer boundary

Bind at the window constructor and [feature editors](desktop-consumers.md).
Use [browser and remote integration rules](remote-consumers.md) for connections,
draft uploads and grants. Review the [architecture gate](architecture-enforcement.md)
when a consumer gains access, even if no public signature changes.
