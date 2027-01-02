# Agora Desktop architecture

Start with the [development workflow](development/README.md). Update this map in
the same change as a dependency, state owner, lifecycle, control path or
verification entry. Keep product details in the linked contracts and the
actual declarations in the [interface guide](development/interfaces.md).
Check [operations](development/operations.md) before touching user data,
external services, running processes or distribution artifacts.

## Dependency direction

```text
AgoraDesktop (Avalonia, native OS adapters)
    └── Agora.Execution (composition, commands, projections and effects)
          ├── Agora.Runtime (pure decisions and identities)
          ├── Agora.Storage (SQLite and durable records) → Agora.Runtime
          └── Agora.Providers (wire formats and stream decoding)
```

Arrows are direct production project references. The native UI depends on
Execution. Keep platform controls and dispatchers out of lower layers.
Runtime and Providers do not reference each other. The execution layer
translates provider events to identified effects. Runtime tests exercise
the lower four projects. UI tests reference the native client.

## Who owns a change?

| Scope | Owner and lifetime | Boundary |
| --- | --- | --- |
| Process | [DesktopRuntime](development/runtime-boundaries.md) assembles the host, stores, services and adapters | Expose feature capabilities to callers. New state machines have their own types. Do not add feature parts to DesktopRuntime. |
| Conversation | RuntimeHost and ConversationRuntime serialize commands by identity | The reducer decides legal transitions and effects. Late results must match the current owner, Run, pass and effect. |
| Provider | [Configuration, context and provider passes](development/provider-boundaries.md) | Compile history and retained IDs from the same budget. The client classifies transport failure. The worker restores attempt state before retry. |
| Persistence | [SqliteConversationStore](development/storage-boundaries.md) owns graph transactions | Admission, checkpoints, terminal writes and recovery have separate preconditions. [Footprint reports](development/storage-presentation.md) use a separate reader. |
| Visit | ChatPresentation, ComposerSession and [ContextPresentation](development/context-presentation.md) | A change of selection invalidates the old projection. Draft identity and the running conversation have distinct lifetimes. |
| Window | MainWindow attaches controls, coordinates navigation and disposes subscriptions | Keep focus, layout and animation local. Delegate state calculation, asynchronous work and writes to a presentation or command owner. |
| Browser | [WebBrowserSession](development/browser-boundaries.md) owns one authenticated socket and its bounded inbox | Serialize navigation, invalidations, commands and publication. Search workers return results to this actor. Keep attachment identities tied to successful delivery. |
| Remote | Filo session adapters | Translate requests and revalidate access and graph revision. An open sheet, visible action or previous grant cannot authorize a later mutation. |
| Scheduled work | Automation workspace and execution services | A trigger enters the existing execution and persistence boundaries. A missing model cannot silently select a different target. |

## Ownership across an asynchronous boundary

- A window composes [feature presenters](development/ui-components.md#per-window-feature-lifetimes).
  Model loading captures both a view visit and a catalog request. The page can
  discard the result. Accepted generation and persistence belong to the runtime.
- The [process services](development/runtime-ownership.md) own credentials, tools,
  voice, automation and Remote input. Keep the public runtime API compatible.
  Extend the responsible service first.
- The [conversation mailbox](development/conversation-ownership.md) serializes
  mutations. GuidanceQueue owns pending entries. RunAdmission checks durability.
  RunExecution binds worker transitions and RunOwnership identifies the active
  owner. A delayed failure or stop must never claim a replacement run.
- [ConversationWriter](development/storage-boundaries.md) serializes database
  transactions. Operation types own their SQL. Publish changes after commit.
  A failed observer must not cause a committed write to be replayed.

## Trace a request

1. Freeze the selected draft and attachments. Resolve configuration outside
   the UI thread. Reject stale ownership before submission. See [chat and queue](development/desktop-parity.md#chat-ownership-and-submission).
2. Admit a direct request or retain busy guidance. Acceptance and final
   settlement are separate observations. [Queue admission](development/queue-alignment.md)
   preserves separate FIFO input rows and one model placeholder in a fresh
   Run. The last retained Send selects the model. Keep all applicable denials.
3. The [agent loop](development/agent-loop-parity.md) applies ordered effects.
   Keep provider I/O, tool waits and UI callbacks outside transactions. Close
   checkpoint intake before committing the terminal result. Stop targets the
   exact owner. A storage retry cannot execute the provider again.
   [Provider replay](development/retry-alignment.md) stays in the same pass.
   Publish the pre-attempt snapshot before waiting and keep prior committed
   tool rounds. Never execute a provisional tool batch.
4. Project the selected branch back to views. Context and retained IDs publish
   together for the same visit. [Compact commands](development/compact-commands.md)
   recheck marker identity, selection and remote grants at mutation time.
5. Leave orphaned conversations dormant at startup. At [explicit open](development/open-recovery.md)
   `RuntimeHost.RecoverOpenedFamilyAsync` checks the selected owner first and
   then eligible direct children. `ConversationRecovery.Validate` borrows the
   writer gate and rechecks ownership inside each transaction. Native selection,
   WebUI open and the first Remote page use this boundary. Older pages do
   not trigger another repair. Preserve receipts and never replay delivery.

Compare the three [Android reference cases](development/agent-loop-parity.md#alignment-with-android)
using the [implementation routes](development/interfaces.md#shared-runtime-contracts).

## Browser ownership

Embed the shared Android assets. The [browser contract](development/browser-boundaries.md)
separates socket ownership from projection, search, message details and upload
handling. For [existing-chat sync](development/webui-chat-sync.md), `WebChatSync`
binds one offer to the socket, current view, drawer target, pair and grant.
Peer admission revalidates the target. Only the confirmed state is returned.
New Chat keeps a separate policy. Use [long-trace cases](development/webui-long-traces.md)
to check browser rendering independently of transport and server construction.

## How to extend and verify

- Follow [extension rules](development/extension-guide.md), [native naming](development/native-ui-naming.md)
  and [UI components](development/ui-components.md). A native control can
  follow WebUI design while remaining an Avalonia implementation. Preserve
  actual WebUI, Web Search and protocol names.
- The chat shell delegates mounted row lifetime to MountedMessages, tool sections
  to ToolDetailPanel and native Markdown publication to MarkdownView. MessageViewport
  applies composer clearance and drawer width before layout, preserving idle reading
  anchors without taking over live scroll motion. Run `--message-geometry` in the
  isolated UI runner for these transitions. Preserve the
  [streaming and selection rules](development/avalonia-long-traces.md). The embedded
  browser uses the same [trace renderer](development/webui-long-traces.md) as Android.
- New handwritten partial declarations require a concrete shared generated
  type and review. Follow [partial classes](development/README.md#partial-classes)
  and the [retirement guide](development/partial-retirement.md).
  The [aggregate budgets](development/Architecture/limits.tsv) and
  [declaration inventory](development/Architecture/declarations.tsv) describe
  existing debt. Reduce both as responsibilities move out.
- Use [platform integration](development/linux-desktop.md) for OS services.
  Desktop packages omit Filo binaries. [FiloManager](Agora.Execution/FiloManagement/FiloManager.cs)
  resolves releases only for user-initiated install and upgrade checks. The platform
  driver verifies the selected asset before [installation consent](development/desktop-settings.md#filo-service-actions).
  [Native integration](development/native-integration.md) covers settings,
  media, shell and tools. [Replica behavior](development/crdt-sync.md) and
  [transport](development/e2e-transport.md) govern cross-device writes.
  [Cold reopen](development/sync-text-prototype.md#unchanged-conversations-after-process-restart)
  uses SQLite 11 transaction triggers to invalidate per-family inventory proofs.
  Execution checks current grants and verifies receipts on every exchange.
  Storage resolves the granted owner and probes its live Run slot in one read
  transaction per check. Only signed inventory headers survive a restart as
  proofs. Never cache a generation decision for the page.
- Run [baseline checks](development/verify-baseline.ps1) following the
  [engineering checks](development/README.md#engineering-checks). Apply the
  [parity matrix](development/cross-client-parity.md) and record both
  [closeout results](development/operations.md#required-closeout-for-every-task).
  [UI scenarios](development/ui-test-boundaries.md) own setup and disposal
  for each isolated window. Keep the installed application and profile untouched.

## Window and runtime ownership

ChatToolCatalog registers DeepSeek hosted search separately from Web Search.
WebSearchConfiguration resolves standalone DeepSeek opt-in through the published
provider snapshot. Only an availability flag crosses into WebSearchSettings.
Exercise fresh and switched requests in DeepSeekSearchTests. For deepseek-flash,
the composer keeps the stored choice inactive without Thinking. The serializer
accepts standalone hosted search without Thinking but rejects mixed requests
in that mode. A declaration leaves the choice of tools to the model.

LinuxWindowControls selects the caption host before mounting a native child.
Wayland sessions retain the managed ClientWindowFrame even under XWayland.
Exercise the same frame with the isolated `--linux-caption` UI test.

BuiltInSystemPrompt owns the editable stock template and exact startup upgrades.
PromptTemplate resolves `current_model_id` from the request model on both desktop platforms.
[Library sync](development/sync-libraries.md) carries template items, never the resolved ID.

PromptLibrary sets the Linux instruction store boundary at the application
data directory. InstructionFileStore guards that directory and its descendants
on each access. See [Linux instruction directories](development/linux-desktop.md#instruction-directories).

[Runtime services](development/runtime-ownership.md) own chat, shell, prompt,
automation and voice policy. DesktopRuntime composes them and retains its
compatibility API. [Window collaborators](development/voice-drawer-lifetimes.md)
handle voice leases, navigation and dialogs. VoiceInputBar owns each dictation
trace through transcription and retires it before another capture can appear.
VoicePreviewWindow owns app preview chrome. The platform capture sessions own permissions and release.
VoiceDevices shares the window's input/output choices between settings and the in-call New Chat slot. Windows
resolves stable endpoint IDs immediately before opening WinMM handles. VoiceCall
serializes microphone replacement inside the original device lease.
ConversationMedia owns viewer focus
and branch validation. ComposerFileInput samples the draft owner before I/O.
ScrollAffordances owns motion and masks. Keep the selected branch, mount, stop
and close transitions coordinated in the window. See
[Remote answer media](development/remote-answer-media.md) for the separate
authenticated download path.

## Composition and authority

[Window and editor capabilities](development/desktop-consumers.md) are bound in
MainWindow.axaml.cs. The shell keeps the profile lifetime and the selected visit.
Presentation, drafts, peer navigation and settings bind to their own operations.
During [settings navigation](development/desktop-settings.md), the shell hosts
both pages across the full pane. Each page owns its header and content width.
A stored delegate may still keep its target alive. Unsubscribe or revoke it
when the corresponding visit or service ends. Never pass a runtime through a
page options object. See [remote consumers](development/remote-consumers.md) for
HTTP, socket and Filo boundaries. Check [durable type and consumer limits](development/architecture-enforcement.md)
on every change, including reductions below discovery size.

## Optional Tailcat transport

The per-device selector keeps IP/URL as default. SSH and legacy pairing
stay unchanged. A masked Tailcat address is a secret independent of API keys.
Use a compact region-index address with PSK, never DNS, redirects, proxies,
logs or tool output. Keep the credential in the private device profile.
Only explicit use starts networking. No IP fallback on errors.
Conch 14216 and Filo 7435 use their existing authenticated protocols.
Do not delegate a Tailcat endpoint to a file-transfer peer.
Desktop offers LAN or Tailcat for pairing. Android recognizes the invitation
and connects to Desktop on virtual 39453 with the same pinned TLS, comparison
and approval. Cancel closes pending connections. Old Filo lacks the route
and requires an update and explicit configuration.
Test missing capability, malformed codes, private state, cancellation and
old LAN flows separately from active tunnel and relay/direct path evidence.

Build the bridge from `native/tailcat` using Go 1.27.4 and the checked-in tags.
Windows builds a c-shared DLL with a C compiler. Linux runs the packaged
`agora-tailcat` executable on demand to isolate Go and CoreCLR signal
handlers. Its private stdio carries requests, never argv. EOF releases
the child. For cross-packaging include the target Go helper alongside
the prebuilt GTK helpers. Old installations without it remain upgradeable.

### Local pairing and transport verification

Terminal codes are untrusted drafts and never grant access on scan. The sync
owner separates interface binding, phone target and roster identity. PeerTarget
validates TCP targets. PeerRouteWindow and RouteUpdate negotiate a short-lived
signed route proof with pinned mutual TLS. Credentials remain in the protected
profile. Old routes persist until the candidate is authenticated. The transport
change preserves all grant, roster, conversation and receipt identifiers.
