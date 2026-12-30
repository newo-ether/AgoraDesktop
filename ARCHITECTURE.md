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
| Process | DesktopRuntime assembles the host, stores, services and adapters | Expose feature capabilities to callers. New state machines have their own types. Do not add feature parts to DesktopRuntime. |
| Conversation | RuntimeHost and ConversationRuntime serialize commands by identity | The reducer decides legal transitions and effects. Late results must match the current owner, Run, pass and effect. |
| Persistence | SqliteConversationStore owns graph transactions | Admission, checkpoints, terminal writes and recovery have separate preconditions. [Footprint reports](development/storage-presentation.md) use a separate reader. |
| Visit | ChatPresentation, ComposerSession and [ContextPresentation](development/context-presentation.md) | A change of selection invalidates the old projection. Draft identity and the running conversation have distinct lifetimes. |
| Window | MainWindow attaches controls, coordinates navigation and disposes subscriptions | Keep focus, layout and animation local. Delegate state calculation, asynchronous work and writes to a presentation or command owner. |
| External client | WebUI and Filo session adapters | Translate requests and revalidate access and graph revision. An open sheet, visible action or previous grant cannot authorize a later mutation. |
| Scheduled work | Automation workspace and execution services | A trigger enters the existing execution and persistence boundaries. A missing model cannot silently select a different target. |

## Trace a request

1. Freeze the selected draft and attachments. Resolve configuration outside
   the UI thread. Reject stale ownership before submission. See [chat and queue](development/desktop-parity.md#chat-ownership-and-submission).
2. Admit a direct request or retain busy guidance. Acceptance and final
   settlement are separate observations. A queue row has its own identity.
3. The [agent loop](development/agent-loop-parity.md) applies ordered effects.
   Keep provider I/O, tool waits and UI callbacks outside transactions. Close
   checkpoint intake before committing the terminal result. Stop targets the
   exact owner. A storage retry cannot execute the provider again.
4. Project the selected branch back to views. Context and retained IDs publish
   together for the same visit. [Compact commands](development/compact-commands.md)
   recheck marker identity, selection and remote grants at mutation time.
5. On restart, recover orphaned work without replaying tools. See the
   [open differences](development/agent-loop-parity.md#open-differences) before
   assuming identical timing across clients.

## How to extend and verify

- Follow [extension rules](development/extension-guide.md), [native naming](development/native-ui-naming.md)
  and [UI components](development/ui-components.md). A native control can
  follow WebUI design while remaining an Avalonia implementation. Preserve
  actual WebUI, Web Search and protocol names.
- New handwritten partial declarations require a concrete shared generated
  type and review. Follow [partial classes](development/README.md#partial-classes).
  The [aggregate budgets](development/Architecture/limits.tsv) and
  [declaration inventory](development/Architecture/declarations.tsv) describe
  existing debt. Reduce both as responsibilities move out.
- Use [platform integration](development/linux-desktop.md) for OS services.
  [Native integration](development/native-integration.md) covers settings,
  media, shell and tools. [Replica behavior](development/crdt-sync.md) and
  [transport](development/e2e-transport.md) govern cross-device writes.
- Run [baseline checks](development/verify-baseline.ps1) following the
  [engineering checks](development/README.md#engineering-checks). Apply the
  [parity matrix](development/cross-client-parity.md) and record both
  [closeout results](development/operations.md#required-closeout-for-every-task).
  The isolated UI fixture leaves the installed application and its profile alone.
