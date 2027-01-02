# Desktop interface and integration guide

Follow the [workflow](README.md). Pick the narrowest existing route below.
A route points to the declaration that owns types, defaults and overloads.
Before adding a capability record product states, then its exact interface,
caller, integration, errors and compatibility with the [template](feature-template.md).
Add new routes here and link their owning contracts. Update the
[architecture map](../ARCHITECTURE.md) when a boundary moves.

## Binding a new operation

Trace the call into [process services](runtime-ownership.md), [conversation
ownership](conversation-ownership.md) or [storage](storage-boundaries.md). Bind a
narrow delegate or role at the window composition root. Document the caller,
snapshot identity, commit point, completion signal, failure and cancellation.
Do not add a window part or expose a mutable runtime field for convenience.

| Route | Inputs and output | Lifetime check |
| --- | --- | --- |
| [ChatModelSelection](../AgoraDesktop/Chat/Composer/ChatModelSelection.cs) | `LoadChatModelAsync(id, menu)` returns whether the result belongs to this visit | Wait for provider restoration. Check request, visit and closure before applying state or reporting failure. |
| [ManualCompaction](../AgoraDesktop/Chat/ManualCompaction.cs) | Capture the current configuration and optional expected replacement row. Await the run completion. | Check the original visit before opening, refreshing or notifying. Keep the runtime persistence barrier. |
| [PageMenus](../AgoraDesktop/Controls/Material/PageMenus.cs) and [PageDialogs](../AgoraDesktop/Controls/Material/PageDialogs.cs) | Open one layer and restore focus. Return the selected action or dialog result. | A stale close or deferred focus must match the same presentation. Respect the active dialog's visual subtree. |
| [SegmentDetails](../AgoraDesktop/Chat/Messages/SegmentDetails.cs) | Apply a path update to the active segment or group. | Check message, run, ordinal and stream or tool identity before patching. Preserve the list offset on back. |

## Command and presentation surfaces

| Extension | Caller and output | Ownership and rejection |
| --- | --- | --- |
| Runtime composition | [DesktopRuntime](../Agora.Execution/DesktopRuntime.cs) wires capabilities and owns process resources. Pick the narrowest [feature owner](runtime-boundaries.md) for the caller. | Keep authorization live through admission. Preserve cancellation, resource disposal and the documented lock order. Follow [partial retirement](partial-retirement.md) before adding a type. |
| Timeline | [ChatPresentation](../Agora.Execution/Chat/ChatPresentation.cs) takes `Select(id)` and `ReadAsync(id, recover, liveOnly, replacement)` returning `Task<ChatFrame>`. | A visit owns only its selection and publications. Ignore late frames on navigation. Follow [chat ownership](desktop-parity.md#chat-ownership-and-submission). |
| Draft or Send | [ComposerSession](../Agora.Execution/Chat/ComposerSession.cs) freezes to `FrozenComposerInput`. `SubmitAsync` takes that input, conversation, configuration, cancellation, commit callback and optional voice metadata and returns `Task<SendReceipt>`. | Freeze may reject changed ownership or attachments. Preserve later edits. [BranchCommands](../Agora.Execution/Chat/BranchCommands.cs) owns branch operations. |
| Run or effect | [RuntimeHost](../Agora.Execution/Conversations/RuntimeHost.cs) owns conversations. Extend the [pure reducer](../Agora.Runtime/ConversationRuntimeReducer.cs) and [execution contracts](../Agora.Execution/Conversations/ExecutionContracts.cs) together. | `ExecutionRun.Acceptance` returns `Task<bool>`. `Completion` returns `Task<ExecutionResult>`. Check persistence separately from status. Follow [loop parity](agent-loop-parity.md). |
| Context | [ContextPresentation](../AgoraDesktop/Chat/ContextPresentation.cs) accepts selection and refresh inputs. It publishes usage and retained IDs for one visit. | Keep cancellation, throttling and stale-result handling with [the presentation](context-presentation.md). Dispose when detaching observers. |
| Filo installation | [FiloManager](../Agora.Execution/FiloManagement/FiloManager.cs) prepares an online install or upgrade on request. | [Service actions](desktop-settings.md#filo-service-actions) keep local management offline and separate downloads from approval. |
| Compact or Remote | [CompactCommands](../Agora.Execution/Generation/CompactCommands.cs) prepares guidance or rejects with null. [FiloSession](../Agora.Execution/FiloSession.cs) supplies the validated target for remote mutations. | Follow the [command contract](compact-commands.md). Reject stale graph revisions, losing grants and replaced rows. A missing target cannot become an ID-only remote mutation. |

## Shared runtime contracts

Use the [Android comparison cases](agent-loop-parity.md#alignment-with-android)
when extending these paths. Record request order and durable results separately.

| Change | Entry and boundary |
| --- | --- |
| [Queue admission](queue-alignment.md) | [ConversationRuntime.SendOrQueueBatchAsync](../Agora.Execution/Conversations/ConversationRuntime.cs) returns `Task<SendReceipt>`. `Guidance.PrepareBatch` selects the last retained input and combines denials. `Guidance.AdmissionRows` builds the parent chain for [one transaction](../Agora.Execution/Conversations/RunAdmission.cs). Reconcile uncertain commit by Run ID before restoring the batch. |
| [Retry after partial output](retry-alignment.md) | [OpenAiChatClient](../Agora.Providers/OpenAi/OpenAiChatClient.cs) emits `ProviderStreamEvent.Retrying` before the cancellable delay. [OpenAiChatWorker](../Agora.Execution/Generation/OpenAiChatWorker.cs) restores the pre-attempt snapshot. [CheckpointPayloadMerge](../Agora.Storage/CheckpointPayloadMerge.cs) drops superseded attempt fields. Preserve committed rounds and never execute an unaccepted batch. |
| [Open recovery](open-recovery.md) | [RuntimeHost.RecoverOpenedFamilyAsync](../Agora.Execution/Conversations/RuntimeHost.cs) takes a selected conversation ID and cancellation token. [ConversationRecovery.Validate](../Agora.Storage/Sqlite/ConversationRecovery.cs) checks membership, live ownership and expected Run inside each repair transaction. Open the selected owner first and skip unrelated families. |

## Execution adapters

- **Provider.** Follow [provider boundaries](provider-boundaries.md) for configuration,
  branch compilation, retained history and capability controls. Keep the wire decoder in [Providers](../Agora.Providers/Transport/IProviderStreamDecoder.cs).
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
  Complete the [tool presentation checklist](#tool-presentation-checklist) for
  each new tool and each new operation behind a search/call router.
- **Automation.** Inject [ITaskWorkspace](../Agora.Execution/Automation/ITaskWorkspace.cs)
  into editing and task views. `CanRunTask(model)` checks eligibility.
  `RunTaskNowAsync(ScheduledAgentTask)` returns `Task<string?>`. Keep credentials
  outside the editor. Test missing models, task replacement and duplicate triggers.
  [Loop controls](native-integration.md#conversation-loop-controls) use the claimed occurrence, never a caller-supplied chat ID.
- **Settings.** Select the [page owner](desktop-settings.md) and route writes
  through [SettingsWrites](../AgoraDesktop/Settings/SettingsWrites.cs) where
  applicable. Flush pending edits before leaving the owner. Preserve draft
  and report a failed commit. Verify stale selection after credential resolution.

## Tool presentation checklist

Include the following in the same change as the tool. These requirements also apply
when displaying a routed operation from another client. They do not grant execution
capabilities to a client that only renders the history.

1. Bind the canonical tool or operation ID to a localized action title, icon, summary
   rules and error formatter. Use `ToolLabels`, `ToolDetails` and `ToolStrings` under
   `Agora.Execution/ToolPresentation` for both native cards and WebUI. Supply all
   supported locales, quantity forms and accessible text. Keep protocol names, model
   payloads, copied arguments and user-defined names unchanged.
2. For schemas obtained through tool search, give search and call separate localized
   titles. Follow MCP streaming behavior. Start with a generic call title, then resolve
   the complete top-level selector as soon as its closing quote arrives. Use a bounded
   JSON prefix (4096 characters), not substring matching. Ignore partial, nested or
   unknown IDs. Fall back to parsed arguments when the selector is beyond the bound.
   For app-owned operations use a lookup table (LUT) from router and exact ID to locale
   resource keys. For example, `remote_search_tools` displays `查找远程工具` in zh;
   `remote_call_tool` changes from `使用远程工具` to `读取远程消息` on root `name`
   equal to `read_messages`. Update the same card before the result arrives. Keep stable
   IDs for locale changes and offline replay. Preserve external MCP metadata when no
   built-in mapping exists. Never infer permissions from display metadata.
3. Write operation-specific active, completed, empty, failed and stopped summaries.
   Cover timeout and background states where applicable. Distinguish unknown counts
   from zero, a page from the entire collection, and submission from confirmed delivery.
   Keep message bodies and opaque routing IDs out of the summary.
4. Resolve failure from recorded state and recognized error envelopes before formatting.
   Map known codes to localized reasons. For `ok: false` with `error.code` equal to
   `not_authorized`, show `未获远程访问授权` in zh and retain the exact code in Result.
   For unknown failures use a safe diagnostic, then a readable code, then a localized
   action fallback. Support legacy strings. Strip wrappers and cap the short reason at
   160 characters using `FailureReason`. Keep safe diagnostics and actionable recovery
   hints in the detail body. Never reinterpret successful user content, `error: null`,
   a normal shell exit code or Stop as a failure. Formatting must never retry an action.
5. Extend `Agora.Runtime.Tests/ToolPresentation` and WebUI tests. Check every bundled
   selector and known error code against every locale. Exercise split and escaped names,
   nested keys, unknown/late names, partial and malformed results, the lifecycle above,
   and replay after switching languages. Verify actual card and detail text, not just
   resource key presence. Record verification and outstanding gaps before merge.

## Built-in display terminology

Use the same term across settings, model pickers, tool titles, summaries, errors and
WebUI. In simplified Chinese use `提供商` for the model provider, `显示提供商名称`
for the model editor switch, `ChatGPT 账号` for the built-in account and `远程` for
Remote controls. In traditional Chinese follow the settings label `服務商` and use
`遠端` for Remote. Keep translated labels separate from provider IDs, credential keys,
protocol fields and custom names. Verify existing and new conversations after changing
language. Do not use a global replacement on stored text.

## Storage and external boundaries

| Extension | Integration and result | Required evidence |
| --- | --- | --- |
| Durable graph | [SqliteConversationStore](../Agora.Storage/Sqlite/SqliteConversationStore.cs) owns transactional writes. Choose a [storage boundary](storage-boundaries.md) for reads, decisions and migrations. [Footprint reader](../Agora.Storage/Sqlite/SqliteConversationFootprint.cs) is read-only. | Test migration and rollback, checkpoint ordering, Stop and replay. Keep [storage reports](storage-presentation.md) off the UI thread. |
| Import, export or backup | [IArchiveTransfer](../Agora.Execution/Archives/IArchiveTransfer.cs) previews a `NativeArchive`. Import and export accept a selection and cancellation token and return `Task<NativeArchiveResult>`. | Verify round trips with Android, selective restore, cancellation and [retention](native-integration.md#desktop-backup-default) after success only. |
| Sync or protocol | Update [graph rules](sync-conversation-family.md), [library rules](sync-libraries.md), [transport](e2e-transport.md) and applicable wire fixtures. Use `SyncProofStore.GenerationActive(pair, root)` for a current, grant-scoped busy check. Null means no authorized owner and must never grant access. Invalidate [restart proofs](sync-text-prototype.md#unchanged-conversations-after-process-restart) on any new projection dependency. | Confirm incremental exchange, revoke and regrant, independent identical records, interrupted writes and replay with isolated profiles. |
| Browser command or projection | [WebBrowserSession](../Agora.Execution/WebUi/WebBrowserSession.cs) orders commands and publication. Follow [browser boundaries](browser-boundaries.md) for search, message details, attachments and prompts. | Test stale results, reconnect and interrupted publication. Exercise [long traces](webui-long-traces.md) using the shared Android assets. |
| Existing-chat sync in WebUI | [WebChatSync.ExecuteAsync](../Agora.Execution/WebUi/WebChatSync.cs) consumes the current browser view and a JSON command. Use [the common wire contract](webui-chat-sync.md) and the existing peer service. | Keep the drawer target distinct from the open conversation. Check the one-use offer again at admission. Use `WebChatSyncTests` with synthetic ownership and cancellation. |
| Native UI regression | [TestApplication](../AgoraDesktop.UiTests/TestApplication.cs) selects feature scenarios. [WindowFixture](../AgoraDesktop.UiTests/WindowFixture.cs) supplies shared interactions. | Follow [test boundaries](ui-test-boundaries.md). Preserve narrow and wide cases, per-window setup and disposal. Use isolated profiles. |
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

### Remote native media

[Filo answer media](remote-answer-media.md) uses existing artifact slots and
reopens through the selected native message. An inline link is a presentation
hint. Only the authenticated reference can request bytes.

## Scope of access

Bind at the window constructor and [feature editors](desktop-consumers.md).
Use [browser and remote integration rules](remote-consumers.md) for connections,
draft uploads and grants. Review the [architecture gate](architecture-enforcement.md)
when a consumer gains access, even if no public signature changes.

All UI changes must pass the [English capitalization rules by role](operations.md#english-capitalization-by-ui-role) and the full localization gate before commit.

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

### Local pairing and changing a sync address

Keep separate Shell, Remote and Device Sync entries. Place the existing information
card under Tips directly above the connection group. On a paired device place route controls
in Edit Device, opened by the paired row or its Edit menu action. Compare the Add Device and Pair Device pages
in both themes at narrow width. Scans populate the owning draft only and never
connect automatically. Keep secrets masked. Filo can be installed from Desktop or
independently with the CLI. Desktop fetches only on demand. The pinned v0.6.2
lacks Tailcat. After an official release verify the archive, revision, hashes,
installer interface, provenance and supported platforms before updating the pins.

Conch codes use a distinct agora-conch-v1 prefix and canonical base64url fields.
Filo still accepts binary-IP v1 and expiring Tailcat v2. Both require local
interactive consent and a private screen. Expiry and clearing do not revoke keys.
Device Sync always uses pinned TLS 1.3 over TCP. Select a local interface separately
from the advertised IP or DNS name. Default TCP port 39453, bracket IPv6 with a
port. The virtual Tailcat port stays fixed. Preserve v1 IPv4 and v2 Tailcat.
Use v3 for extended socket targets. Never route tunnel credentials through DNS.
Address updates use a separate expiring desktop-signed code bound to the current
roster. Confirm a candidate with the original peer keys before committing. Allow
the old network to be down. Cancel and time out temporary listeners without
changing the roster, grants, history, verification code or accepted sync state.
Test legacy enrollment, wrong issuer, cancellation, restarts and both directions.
