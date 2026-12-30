# Desktop runtime ownership

## Contract

Keep the public DesktopRuntime methods and the existing settings interfaces.
Move the state of a feature into its owner. An owner accepts only the stores,
callbacks and capabilities needed for that feature. No new runtime partial,
global registry or runtime-wide back reference is needed.

Provider selection, stored settings, tool descriptions, replies, cancellation,
errors and shutdown order are unchanged. No protocol, schema, default permission,
network destination or migration changes are intended. Desktop-only shell and
vault integration must preserve the same admission and revocation rules as the
existing Android-aligned agent loop.

## Provider boundaries

- ProviderPublication owns catalog and connection revisions, provider binding
  publication and login capture. It uses the original automation admission lock.
  Keep provider key publication and live bindings in the same critical section.
  Vault prompts, network waits and token rotation stay outside this lock.
- ProviderAccounts owns account instances, subscriptions and the account action
  drain. Check the same login and connection revision before and after an
  asynchronous rotation. Ignore replaced instances and shutdown callbacks.
- ProviderConnections owns connection edits, deletion and renaming. A draft
  holds identity and a protected key snapshot until commit or disposal. Recheck
  key, address and revision before publication. Retain unrelated edits.
- ModelCatalogOperations owns enabled models and editor snapshots.
  ModelSynchronization owns fetched models and account-scoped sync.
  A stale fetch cannot change a replaced connection.
  ChatModelChanges resolves selection away from the mailbox and rechecks
  publication, settings and identity at conditional commit.
- Image transcription and generation consume the published provider state.
  Revalidate provider and local file permissions before the associated effect.

## Tool boundaries

ShellToolAccess checks the offered targets against current authorization.
ShellToolSet, ShellTransfers and ImageTools use that same policy. Verify again after
approval and before publication. A Markdown image may only use an authorized
named Conch endpoint after managed copies are exhausted. Keep the local job
owner, transport cancellation, confirmation, transfer limits and receipt format.
WebSearchTools retains caller-owned clients, disposes only operation-owned clients,
and preserves endpoint restrictions and live permission checks.

## Voice and subagent boundaries

VoiceProfiles checks the profile and provider revisions under one publication gate. Revalidate
preset origin, credential identity, output direction and the source revision
before saving. Keep active-call state separate from saved profiles.

SubagentToolSet captures the original offer and rechecks the live parent run
and SubagentPolicy on tool admission. Never wait on a child from inside
the parent mailbox. Retain a reserved slot until admission or release it on
failure. Both settlement signals re-enter the parent mailbox. Pending receipts
survive a failed delivery. Child deletion must check the parent and the receipt
before sealing the child and completing cleanup.

## Remote composition

DesktopRemoteServices publishes the window's current pairing and theme to the
browser. Keep the lazy WebUI and existing subscription lifetime. Publishing a
palette or a pairing must not start a listener. FiloInput lives for one remote
send. It owns every staged source until the admission result and releases all
of them on failures and cancellation. Recheck installation and shutdown after
preparation, and leave draft rollback scoped to the original owner.

## Scheduled work

AutomationExecution owns durable task and loop claims, admission, the scheduler
and result observation. Publication, automation reservations and archive
admission use the same object lock. Resolve task configuration inside that
lock. For a loop, keep the no-queued-input test and the final claim inside the
conversation mailbox. Notify observers outside the lock. Build a task request
at launch, but defer the loop instruction and tool projection until execution.
Stop the pump before draining the host and await observers before closing tools.

## Conversation controls and Filo

ChatControls owns transient controls, prompt overrides and generation drafts.
Use the same projection for native changes, first-turn admission and remote
preview. A temporary patch may be removed only if it still belongs to the
caller. Persist changes through the conversation mailbox. FiloModels projects
the same effective values and validates requested changes. FiloChat performs
conditional chat edits and first-turn admission with the installation lifetime
and the original model identity. Both services are internal to execution.

## Retire the remaining runtime declarations

The public contract at `0a55c64` is the compatibility boundary. Keep the sealed
type, implemented interfaces, optional arguments, events and constants. Use one
declaration for composition, ordered shutdown and delegation. The constructor
must finish the service graph before enabling the automation pump. Preserve
the startup order of settings migration, instruction stores, shell and
conversation storage, model bindings, automation recovery, backups and account
registration. Remote listeners remain opt-in. No new implementation accepts
a DesktopRuntime reference. Keep command handlers off the public façade.

| Responsibility | New owner and contract | Invariant |
| --- | --- | --- |
| Selected path | ChatPath reads one durable graph | Preserve branch fallback, visible tool-only turns, missing selections and cycle errors. |
| Instructions | PromptLibrary owns files, conflict checks, voice prompt and shared grants | Evaluate the call state after resolving the prompt. Freeze shared library content per prepared run. |
| Request policy | GenerationProjection applies protocol overrides, context defaults and image and plan policy | The effective context budget and pricing use the same settings as the next send. |
| Tool catalog | ChatToolCatalog combines feature offers and hosted tools | Preserve order, per-chat overrides, child and automation exclusions, live permission checks and the distinction between unavailable and disabled tools. |
| Context | ContextPreparation prices retained input, prepares compaction and handles the tool boundary | Preserve threshold rounding, the exact branch, failure blocking and the final cancellation check before handoff. |
| Message admission | ChatAdmission prepares new messages, drafts and child guidance | Re-resolve the current model for each drain. Keep the receipt, rating counter and validation order. |
| Composer | ComposerCommands owns attachment preparation, draft snapshots and voice-frame cleanup | Resolve the same frozen revisions, recheck ownership and release an unaccepted frame. Never cancel a transferred send. |
| Foreground tool lifetime | ShellToolSet registers cancellation for an accepted foreground job | Explicit Stop waits for the bounded stop request even after a poll expires. Application shutdown leaves the remote job running. |

Keep the five-second synchronous stop barrier as long as the run drains
cancellation callbacks. A fire-and-forget stop would report completion before
the remote acknowledgement. No provider operation may execute under this
callback. Keep account rotation and vault reads outside the publication gate.

Before accepting the change compare semantic public signatures, event types,
default arguments, constant values and string literals. Exercise failed and
late admission, explicit Stop versus shutdown, context pricing, prompt changes,
tool availability and composer cancellation. Reverse each change together
with its constructor wiring and tests. There is no storage migration.

## Adding a capability

Add the operation and its tests to the owner above. Inject its narrow dependency
at application composition. New code should call the owner directly. Preserve
an existing DesktopRuntime method when it is part of a public interface. Adding
a feature does not justify a new partial declaration. A new durable operation
must specify its admission check, cancellation owner, receipt and recovery rule
before implementation. Update this page and the architecture index if ownership
or shutdown order changes.

## Verification and rollback

Use isolated Release runtime tests covering blocked credential reads, editor
replacement, cancellation, stale model selection, account tokens, automation,
voice and image consumers, Markdown access, shell approval and transfer, web
tools and disposal. Use synthetic stores, mock transports and loopback fixtures.
Compare public signatures and declaration inventory. Roll back each owner with
its composition and fixture changes. No persisted data needs conversion.

Run the focused checks from the repository root with an isolated output path.

```powershell
$output = Join-Path $env:TEMP ("agora-runtime-" + [guid]::NewGuid())
dotnet test Agora.Runtime.Tests -c Release --artifacts-path $output --filter FullyQualifiedName~RuntimeOwnershipTests
```

RuntimeOwnershipTests exercises four failure boundaries.

1. A provider key changes twice during a delayed model request. Returning to the
   first key still retires the original request.
2. A foreground Conch poll expires. Explicit Stop waits for the one outstanding
   stop receipt. Application exit still preserves the remote job, covered by
   ConchRuntimeTests. Failed stop and transfer aborts log only the exception type.
3. A remote preview and another draft compete for one chat. Failed admission
   cannot remove the first patch. Cancellation preserves later local changes.
4. The catalog retains the prior ordering and dispatch rechecks current
   permissions even after a tool was listed for the current turn.

The first extraction from `1cbfc9e` reduced DesktopRuntime from 27 declarations
and 4,056 lines to 16 declarations and 1,410 lines. The second, from `0a55c64`,
retires all handwritten partials. One composition root remains with public
compatibility adapters. Migrate consumers to narrower interfaces before removing
those entry points. Verification compared all 348 public surface entries with
the previous build (including accessors and default values) and ran the full
runtime suite. All 2,038 enabled checks passed, with six environment-specific
checks skipped.
