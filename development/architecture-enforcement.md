# Architecture verification

## Scope and baseline

The earlier scanner emitted aggregate budgets only when the joined type exceeded
800 lines. The frozen 3a4dbae tree has DesktopRuntime at 758 lines, 27 fields,
204 methods and 246 public declarations. Its recorded field ceiling is 23.
Network lifetime and shutdown ownership now reduce the field count to 22. SqliteConversationStore at 303 lines has
16 fields, 110 methods and 111 public declarations with no previous budget.

Keep the existing large-type discovery rule. Track the named runtime, store,
window, composer, peer, WebUI, Filo and conversation boundaries independently of
length. Include extension surfaces, aliases and declaration edges to the complete
runtime and store. Preserve the exact partial-site review and project direction.
Use Roslyn syntax plus local symbol information. Check a split type and an
unrelated namesake in separate files. Test primary capture, extension aliases,
hidden runtime access and growth in a tiny tracked type.

## Review procedure

Start with [operations](operations.md) and [design limits](extension-guide.md).
Verify against the frozen commit and the candidate with the same scanner.
Identify the capabilities, consumers and lifecycle effects before considering
an exception. Reject growth under an old allowance, retire unused permissions
and never copy a proposal over a reviewed inventory. Exercise the failing case
and an allowed counterpart. Review tests and behavior separately from metrics.
Roll back a rule together with its fixtures and only its own inventory changes.

## Run and reproduce

From the repository root, use the SDK in [the checker project](Architecture/Architecture.csproj).

~~~powershell
dotnet run --project development/Architecture -c Release -- --self-test
dotnet run --project development/Architecture -c Release
~~~

The self-test executes the production scanner on in-memory C# files. It checks
two tiny aggregates, split declarations, a cross-part write and increment,
an unrelated namesake, local and global aliases, individual declarators,
an inferred variable, conditional member
access, a generic wrapper, a primary constructor, both extension syntaxes
and a newly discovered 802-line type. An unchanged set must pass. Removing
the receiver and aggregate allowances and reducing the public count must
produce exactly three growth diagnostics.

For differential review only, append '-- --propose <new-path>' or
'-- --propose-declarations <new-path>' to the normal command. A proposal
does not certify the checkout. Export the earlier source tree and project
files into an isolated directory and execute the **same** checker binary
from that root and the candidate root. Compare each key in the separate
outputs. Never use a changed class's new name or file path as permission
to inherit another allowance.

## What is enforced

* [Program.cs](Architecture/Program.cs) combines all production parts by
  namespace, enclosing type and arity before measuring. Discovery above
  800 lines and the nine named owners are independent. A missing watched
  owner is an error even if the type has no public members. Fields count
  declarators and exclude constants. Methods are ordinary declared methods.
  Public counts include public constructors, individual field declarators,
  properties and events. Primary inputs, auto-properties, explicit interface
  implementations and external extensions have separate ceilings. Base-list
  sizes are diagnostics. Narrowing an interface can increase this number.
* [ConsumerSurfaces.cs](Architecture/ConsumerSurfaces.cs) asks Roslyn for
  the types of parameters, fields, properties, local declarations and
  method results. Aliases, inferred locals, arrays and generic arguments
  can expose a broad dependency. Track declarations by the declaring type,
  including nested types. Separately flag potential retention through fields,
  properties or primary parameters. A primary input can be captured implicitly.
  The window's Runtime declarations are also pinned to their composition file.
  An alias or conditional access does not excuse a direct Host or Store read.
* [limits.tsv](Architecture/limits.tsv) supplies exact ceilings. New keys
  default to zero. [declarations.tsv](Architecture/declarations.tsv)
  separately tracks routine exceptions and hand-written partial declaration
  sites in both production and tests. Removing a partial site requires
  removing its allowance. Check the project graph and both platform builds.
* The scanner uses local production syntax trees and core library metadata.
  It does not substitute for a complete compilation with Avalonia generators,
  package references and each combination of conditional symbols. Review
  lambdas retaining an owner, indirect container lookups, dynamic calls,
  callbacks and inferred expressions lacking a resolved type separately.
  A declaration count is distinct from a count of consumers actually calling
  a member. Recheck both before declaring a dependency removed.

## Frozen evidence and decisions

Independent measurements at 3a4dbae use the order lines, fields, methods,
public declarations. The single MainWindow entry joins ten source parts.

| Owner | Frozen measurements | Boundary decision |
| --- | --- | --- |
| DesktopRuntime | 758 / 27 / 204 / 246 | Restore the dormant field rule. Retain the public compatibility contract. Track additional explicit implementations independently from that contract. |
| SqliteConversationStore | 303 / 16 / 110 / 111 | The new typed interfaces occupy two more declaration lines. The first limit is 305. No implementation, field, method or public member was added. |
| MainWindow | 2988 / 83 / 175 / 2 | Keep one assembly file for temporary Runtime inputs. The old field exposed every part to the full profile. No retained Runtime allowance remains on the window. |
| ConversationRuntime | 407 / 8 / 36 / 17 | Preserve the single lifecycle authority. Verify Stop, admission and settlement under contention. |
| ChatComposer | 251 / 25 / 12 / 1 | Replacing the complete runtime with editor actions and a media root adds one field. Check attach, detach and failed save. |
| PeerWindowSession | 251 / 3 / 10 / 0 | Three primary inputs become six. The new callbacks create, publish and query one peer surface without handing over Runtime. Verify detach, closing and restoration. |
| WebUiService | 648 / 14 / 25 / 14 | One full Runtime becomes root, snapshot reader, media reader, shutdown token, theme reader and connection factory. This accounts for five additional fields and eleven lines. |
| WebBrowserSession | 698 / 30 / 40 / 0 | Keep inbound sequencing and cancellation under the connection owner. Check late responses, reconnects and branch selection. |
| FiloSession | 630 / 9 / 22 / 1 | Keep native grants and revision projection together. Verify indexed downloads, disconnect and retries. |

The baseline has 24 Runtime and 41 Store declaration owners, including
15 and 35 possible holders respectively. A field-to-parameter migration
can increase a constructor or factory count. The separate retention rule
prevents a removed field from quietly returning at the expense of a parameter.
The four Runtime sites in the window's assembly file are inputs to three
constructors and CreateSettingsPanels. None justify a new page-level Runtime
reference. Inspect captured closures as well as these lexical sites.

### Remaining dependency reviews

The exact owner counts are in the limits file. The following are retention
decisions for this change, with the trigger for the next review.

* Runtime ownership remains sensitive at DesktopRemoteServices, FiloSession,
  Sync.LibraryNative, WebBrowserActions, WebBrowserSession and WebBrowserState.
  Audit shutdown, grant checks and connection replacement before extracting
  additional readers. ChatPresentation, ComposerQueueWatch, ComposerSession,
  FiloManagement.FiloManager, FiloRemoteServer, Sync.PeerSyncService and
  MainWindow still have explicit inputs. An input can be narrowed when its
  use no longer composes multiple native operations.
* ArchiveTransfer, AutomationStore and NativeConversationArchive need
  consistent database snapshots. BranchCommands, BranchDeletion and
  ConversationTreeDeletion coordinate selected-tree mutations.
  Check rollback and selected identity
  before extracting another write path.
* DesktopRuntime, ConversationRuntime, RuntimeHost, RunAdmission, RunExecution,
  GuidanceQueue, OpenAiChatGeneration and SubagentToolSet compose run and
  store operations. ConversationRuntime takes one temporary store input.
  Test a stale run, Stop, checkpoint completion, queue drain and tool replay.
  Do not split a transaction to decrease its dependency count.
* Sync.PeerSyncService coordinates authorized transfer. Verify grant
  revocation, branch selection, restored pairings and transfer failure.
* Recheck each remaining direct Runtime subscription in FiloSession and
  WebBrowserSession against its matching disposal or disconnect. Also check
  events reached via narrowed interfaces, which have a different receiver.

### Declaration and hygiene reviews

| Reviewed exceptions | Why retained and how to revisit |
| --- | --- |
| ChatGptResponsesAdapter | GeneratedRegex requires the common partial type. Check version parsing and the generated build. |
| App, ClientWindowFrame, TrayMenuWindow, MainWindow.axaml.cs | Avalonia-generated support. Build both platforms and verify real window startup. |
| MainWindow.Composer, PageActions, Branches, MessageCache, Messages, ConversationSwitch, Settings, Runtime and Shell | Existing window integration only. File identity is pinned. Extract only when a state writer and disposal contract move together. Retire a site when it becomes empty. |
| RemoteSettings.Open, ShellDeviceEditor.Open, VoiceEditor.Open | Existing page lifetimes bind validation and cleanup. Exercise save, failure, cancel and reopening before extracting a control. |
| DirectSendRequest, ScheduledAgentTask, DraftAttachment | Keep admission, scheduled work and persisted draft values coherent. Check replay and migration. |
| DesktopAppearanceOptions, McpServerConfiguration, DesktopSettingsSlider, MaterialMenuItem | Existing settings and control constructors expose stable options. Preserve configuration defaults, keyboard operation and accessibility. |
| HtmlPreviewResources, LinuxKeyring, LinuxCallAudio | Two zero-time permit probes are nonblocking. Keyring and audio bridges still need explicit timeout and cancellation review when changed. |
| ShellToolSet, ShellFiles, CrossfadeSurface, TransitionPicture | Stop and file access synchronize with native operations. Both transition snapshots require a valid drawing lifetime. Check blocked I/O, cancellation and UI responsiveness. |
| AskUserController, ShellAcknowledgement, ShellConfirmationController, ShellFiles, WebUiService | Review each legacy broad catch on the next owner change. Preserve recovery and cancellation. A silent failure must never authorize an operation. |
| DesktopCrashReporter, LinuxExecutionPlatform, WindowsExecutionPlatform, LinuxHtmlBrowser, WindowsHtmlBrowser, HtmlCanvas | Isolate fallback, platform and teardown paths. Test unavailable native services and disposal before changing error handling. |
| ChatGptAccount, DeepSeekAccount, LoopbackCallbackServer, OpenAiIdToken, OpenCodeAccount, ProtectedOAuthCredentialStore | Keep account, credential and callback failure behavior stable. Exercise expiration and denial. Never include secrets in diagnostics. |
| OpenAiChatClient, UsageLedger | Check malformed streams, accounting failures and persistence. Preserve the original failure rather than reporting successful generation. |
