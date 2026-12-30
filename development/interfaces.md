# Desktop interface and integration guide

Follow the [workflow](README.md). Pick the narrowest existing route below.
A route points to the declaration that owns types, defaults and overloads.
Before adding a capability record product states, then its exact interface,
caller, integration, errors and compatibility with the [template](feature-template.md).
Add new routes here and link their owning contracts. Update the
[architecture map](../ARCHITECTURE.md) when a boundary moves.

## Command and presentation surfaces

| Extension | Caller and output | Ownership and rejection |
| --- | --- | --- |
| Timeline | [ChatPresentation](../Agora.Execution/Chat/ChatPresentation.cs) takes `Select(id)` and `ReadAsync(id, recover, liveOnly, replacement)` returning `Task<ChatFrame>`. | A visit owns only its selection and publications. Ignore late frames on navigation. Follow [chat ownership](desktop-parity.md#chat-ownership-and-submission). |
| Draft or Send | [ComposerSession](../Agora.Execution/Chat/ComposerSession.cs) freezes to `FrozenComposerInput`. `SubmitAsync` takes that input, conversation, configuration, cancellation, commit callback and optional voice metadata and returns `Task<SendReceipt>`. | Freeze may reject changed ownership or attachments. Preserve later edits. [BranchCommands](../Agora.Execution/Chat/BranchCommands.cs) owns branch operations. |
| Run or effect | [RuntimeHost](../Agora.Execution/Conversations/RuntimeHost.cs) owns conversations. Extend the [pure reducer](../Agora.Runtime/ConversationRuntimeReducer.cs) and [execution contracts](../Agora.Execution/Conversations/ExecutionContracts.cs) together. | `ExecutionRun.Acceptance` returns `Task<bool>`. `Completion` returns `Task<ExecutionResult>`. Check persistence separately from status. Follow [loop parity](agent-loop-parity.md). |
| Context | [ContextPresentation](../AgoraDesktop/Chat/ContextPresentation.cs) accepts selection and refresh inputs. It publishes usage and retained IDs for one visit. | Keep cancellation, throttling and stale-result handling with [the presentation](context-presentation.md). Dispose when detaching observers. |
| Compact or Remote | [CompactCommands](../Agora.Execution/Generation/CompactCommands.cs) prepares guidance or rejects with null. [FiloSession](../Agora.Execution/FiloSession.cs) supplies the validated target for remote mutations. | Follow the [command contract](compact-commands.md). Reject stale graph revisions, losing grants and replaced rows. A missing target cannot become an ID-only remote mutation. |

## Execution adapters

- **Provider.** Keep the wire decoder in [Providers](../Agora.Providers/Transport/IProviderStreamDecoder.cs).
  One attempt owns `Accept(string)`, `Complete()` and `Fail(ProviderFailure)`.
  Each returns ordered `IReadOnlyList<ProviderStreamEvent>`. Distinguish semantic
  finish from transport close. Add protocol tests and [common cases](provider-cases-v1.json).
  Check cancellation, malformed input, missing terminal events and
  [retry eligibility](../Agora.Providers/Transport/ProviderRetryPolicy.cs).
- **Agent tool.** Compose [AgentToolRegistry](../Agora.Execution/Tools/AgentTools.cs)
  from admitted `AgentTool` definitions. `Definitions()` returns the JSON catalog.
  `ExecuteAsync(ProviderToolCall, CancellationToken)` returns `Task<AgentToolResult>`.
  Keep content, errors and images distinct. Verify missing capability, denial,
  cancellation and exactly one result. Follow [MCP](native-integration.md#stdio-mcp-transport)
  and [job ownership](native-integration.md#shell-ownership-and-verification).
- **Automation.** Inject [ITaskWorkspace](../Agora.Execution/Automation/ITaskWorkspace.cs)
  into editing and task views. `CanRunTask(model)` checks eligibility.
  `RunTaskNowAsync(ScheduledAgentTask)` returns `Task<string?>`. Keep credentials
  outside the editor. Test missing models, task replacement and duplicate triggers.
- **Settings.** Select the [page owner](desktop-settings.md) and route writes
  through [SettingsWrites](../AgoraDesktop/Settings/SettingsWrites.cs) where
  applicable. Flush pending edits before leaving the owner. Preserve draft
  and report a failed commit. Verify stale selection after credential resolution.

## Storage and external boundaries

| Extension | Integration and result | Required evidence |
| --- | --- | --- |
| Durable graph | [SqliteConversationStore](../Agora.Storage/Sqlite/SqliteConversationStore.cs) owns transactional writes. [Footprint reader](../Agora.Storage/Sqlite/SqliteConversationFootprint.cs) is read-only. | Test migration and rollback, checkpoint ordering, Stop and replay. Keep [storage reports](storage-presentation.md) off the UI thread. |
| Import, export or backup | [IArchiveTransfer](../Agora.Execution/Archives/IArchiveTransfer.cs) previews a `NativeArchive`. Import and export accept a selection and cancellation token and return `Task<NativeArchiveResult>`. | Verify round trips with Android, selective restore, cancellation and [retention](native-integration.md#desktop-backup-default) after success only. |
| Sync or protocol | Update [graph rules](sync-conversation-family.md), [library rules](sync-libraries.md), [transport](e2e-transport.md) and applicable wire fixtures. | Confirm incremental exchange, revoke and regrant, independent identical records, interrupted writes and replay with isolated profiles. |
| Native control or WebUI | Use [UI components](ui-components.md), [native naming](native-ui-naming.md), [WebUI synchronization](desktop-parity.md#webui-synchronization) and [platform selection](linux-desktop.md#platform-source-selection). | Test input, theme, focus, motion, resize and disposal on the actual surface. Preserve Android interaction semantics. Desktop crossfade may remain local. |

## Acceptance for an extension

Trace one real caller through registration, invocation, publication and disposal.
Test unavailable, cancelled and delayed completion alongside success. Show which
object validates the target after suspension and which transaction or decision
makes the result durable. Verify a caller can distinguish rejection, acceptance
and completion where these differ. Keep unknown fields and prior defaults when
older peers or stored records can return. Include the [client comparison](cross-client-parity.md)
and [regression record](operations.md#required-closeout-for-every-task).

For dependencies, build tasks, docs, translations, platform integrations or a
new domain with no interface yet, use [operations](operations.md). Define inputs,
outputs, environment, authority, installation and rollback at the smallest
responsible entry point. Do not create a general-purpose registry or a new base
class just to fit this table.
