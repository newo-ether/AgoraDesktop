# Desktop settings, accounts and tools

See the [desktop development contract](README.md) for [backup retention](native-integration.md#desktop-backup-default),
[Shell ownership](native-integration.md#shell-ownership-and-verification) and [baseline verification](README.md#engineering-checks).

## Context and device editors

In Context label the first group Context Window and the global slider Fallback Context
Window. Keep model and chat fields independent. Place Tips directly above the connection group
in Conch, Filo pairing and Device Sync, after any earlier help or device groups. Keep the actual method selector unchanged.
Follow the Shell device row layout. Only the switch changes sync; Options follows it.
The paired phone row and Edit open the same Edit Device page. Disconnect asks for
confirmation before forgetting the pairing, with the existing local Trash warning.
Keep route drafts and offers scoped to the current page and pair. Never resume a paused
device by opening the editor. Back cancels an outstanding offer. Keep the standard
settings layout, translations, motion and narrow viewport behavior.

## Navigation and editor lifetime

The window composes pages with their own settings capabilities. It retains the overlay,
keyboard shortcuts, focus return, theme application and native window services. A page
checks `ISettingsSurface.IsCurrent(page)` before acting on a delayed callback. If a page
rebuilds controls in place, also check the originating row or render generation.

- `DesktopSettingsCategory` stores source labels, groups, icons and help destinations.
  Translate them when creating each shell. The navigation pane appears at 840 logical
  pixels. Resizing keeps the active editor and input. Changing language builds a new
  shell and restores the language page's offset and selected option.
- `DesktopSettingsNavigation` owns the current target. During a fade the outgoing
  page stays visible. Center each page's heading, actions and viewport at its own
  content width (1000 for Remote, 840 by default). Switching categories must not
  resize the outgoing content during the fade. Only the current page handles Back,
  including Escape on wide layouts where the button is hidden. Tasks use the same
  page stack without the pane.
- For a dirty provider connection or prompt, Back, the side pane and closing Settings
  ask the same discard question. Cancel retains the draft. Discard continues the
  chosen action once. Save releases the guard after a successful commit. Voice, MCP
  and Shell editors check their own unsaved fields and credentials.
- `SettingsTextSave` captures the input for a 500 ms debounce. Navigation, detach
  and exit flush accepted edits. `SettingsWrites` tracks confirmations and writes.
  Exit dismisses unanswered deletion dialogs and waits for accepted operations.
  UI feedback requires the original page to remain current. A native picker grants
  no permission to commit a selection after its page closes.
- `ArchiveActivity` coordinates pickers, archive transfers and storage reports.
  Exit joins superseded reports too. `BackupSettingsSection` owns the visible
  choices. Its custom editor selects the current count, accepts positive integers
  through 2,147,483,647 including Arabic-Indic and full-width digits, and retains
  invalid or rejected input. Save commits before the dialog disappears.

## Filo service actions

Installing or starting Desktop, opening Remote and refreshing status never download
Filo. On Windows and Linux, **Install Filo** uses `FiloManager.PrepareAsync`
to download just the selected platform asset from the GitHub release pinned in
`FiloRelease.Install`. Verify its pinned SHA-256 before inspecting the payload.
When changing this pin, update the tag, commit and all three digests together and
verify all three published assets. Only explicit upgrade checks query GitHub's
latest release API and use the release checksum list. Skip the asset download for
the installed revision. Verify release identity before offering a plan. Upgrades must include
the installed revision in their ancestry. Failure or cancellation before approval
must leave the service untouched. A new click retries, respecting any rate limit.
Only `ApplyAsync` can install after client selection and confirmation. Changes to
client selection, pairing, start, stop, restart and removal use the installed copy
without contacting the release service. Test these boundaries in `FiloManagerTests`.


Remote keeps version, service state, connected agents and action progress on
the settings page. Send transient results, including no update, rate limits,
cancellation and operation errors, through the current settings surface's
`Notice` method. Never insert a notice row or move the controls. Use the
theme's Error color for both the uninstall icon and title, keeping the
retention description muted. Test both widths with `--remote-settings`.

## Preference updates

`DesktopSettingsStore` binds keys and defaults to `SettingValue<T>`, `SettingToggle`
and domain-specific groups. Apply edits to the latest document under its writer lock.
Check the displayed value and any linked permission there. On conflict, leave the
document untouched. Keep unknown local fields in edited records. Portable imports
use the separate allowlist and activation rules in `NativeSettingsArchive`.

| UI area | Local keys and defaults when absent | Commit behavior |
| --- | --- | --- |
| Language and help | `appLanguage` follows the system, `showDocumentationFab` on | Selecting a language rebuilds the localized view. |
| Skills | `accessSkills` off, `accessSkillsModify` inherits read access if missing | Check both flags. Preserve imported read-only access until the user changes it. |
| Shell | `shellEnabled` and `shellConfirmEnabled` on, `localShellEnabled` off | Independent switches. Preserve local consent and job ownership. |
| MCP and automation | `mcpToolsEnabled` and `automationToolsEnabled` off | Enabling a server and enabling the MCP tool group are separate UI actions. |
| Conversation search | `accessPastConversations` on, `searchContextWindow` 8, `searchMatchLimit` 10 | Commit the changed field only. |
| Web Search | `webSearchEnabled` on, `webSearchProvider` resolves to Exa, `webSearchNumResults` 5 | SearXNG requires an explicit URL and JSON output. The URL uses delayed save. An empty URL sends no request. Keys belong to the selected search provider. |
| Images | `imageTranscriptionEnabled` and `imageGenEnabled` off, `imageTranscriptionBatchSize` 3 | Merge target models in the transaction. Check the connection again after asynchronous input preparation. |
| Voice | `speechRecognitionEnabled` and `textToSpeechEnabled` off | Profile Save checks the original direction, profile and credential source. |
| Automatic backup | `desktopBackup` disabled, period 24 hours, deletion off, `MaxCount` 3 | Compare displayed options under the schedule lock and settings lock. Preserve positive existing counts and nested category extensions. |

For subagent capacity changes, publish the setting before signaling waiters. Read
limits outside the capacity lock and recheck the notification version on entry.
An already running subagent keeps its slot if the new limit is lower.

## Provider connections and requests

`ProviderSettingsSession` owns account subscriptions and pending model sync work
for the window. The catalog and model pages detach independently. `ProviderState`
determines the translated status. An account label or address remains literal,
even if it matches a translation key. Display the localized credential-store
warning when the platform vault is unavailable.

- `ProviderKeyStore` uses the same vault selected at startup. Keep legacy
  single-key records until an explicit edit. The `providerKeys` object carries key
  IDs, labels and the active ID. Keep credentials out of settings and diagnostics.
  Windows uses Credential Manager and Linux uses Secret Service. Isolated tests
  use an in-memory vault.
- Provider edits share `automationGate` with model selection and automation
  admission. Perform vault operations outside the settings writer lock. Recheck
  the connection and key metadata when applying changes to the latest document.
  During a synchronous vault callback, readers see the prior committed keys.
  Compensate failed edits in reverse order after checking each current value.
  The vault API provides no atomic comparison with other processes.
- `ProviderCatalogSnapshot` resolves a model using one settings snapshot.
  Publish a complete selection through `ProviderBindings`. Model toggles change
  the affected row and the default together. A connection change or a new login
  invalidates delayed sync and editor operations. A token refresh within the
  same login keeps that login's identity.
- A built-in ChatGPT, DeepSeek or OpenCode account uses its catalog endpoint.
  A custom provider with the same display name follows its own protocol and URL.
  Account-backed image transcription remains available. Image generation rejects
  unsupported account connections at execution. Preserve anonymous local servers.
- `TaskProviderMap` records local identities in `desktopTaskProviderIds` on rename
  or removal. Existing tasks follow a rename. Reusing an old name cannot grant
  an old task access to a different provider. Explicitly reselect the model to
  authorize a replacement. Toggling the schedule leaves its binding unchanged.
  Portable archives omit the identity map. A legacy task with no prior identity
  history still uses its original name. Earlier name reuse cannot be reconstructed.
- Startup disables loops. A live loop checks the conversation's selection, provider,
  endpoint and login before consuming another iteration. An explicit model choice
  updates the live binding after the conversation change commits.

## Tools and credentials

DeepSeek Search in Web Search uses the standalone tools endpoint. Default to a
dedicated credential. Reuse only an active built-in DeepSeek key at the official
base or /v1. Missing keys disable opt-in but always allow opting out. Follow
the [shared switch rule](ui-components.md#before-any-ui-change) while checking
the key and when it is missing. Keep the missing-key hint fully readable and
the dedicated key field editable when reuse is off, as in Compose. Preserve
the hidden dedicated key and never use it as fallback while reuse is on.
Provider changes retire the editor. Keep this choice independent of Thinking
and the hosted model tool.

The proxy and Web Search editors have separate vault namespaces. Changing the
proxy endpoint, search provider or relevant enable switch invalidates the old
credential editor. Voice previews and saves check the provider revision, preset,
direction and endpoint before reusing a provider key.

`ShellDeviceCatalog` and `McpServerCatalog` issue an entry per published device
or server. Obtain a current entry before opening an editor or confirming a
deletion. Recreating an ID invalidates previous entries even when labels match.
Patch the affected row and preserve extensions and unrelated devices. Keep an
unreadable Shell credential reference on a compatible rename. Never move it to
a different target. SSH still requires host-key verification.

Streamable HTTP and SSE accept user-defined headers on both HTTP and HTTPS
endpoints, including non-loopback hosts. Prefer HTTPS for tokens. HTTP exposes
headers in transit. McpServerConfiguration validates syntax, rejects control
characters and reserves transport headers. Do not transfer session headers to
a different SSE authority or allow HTTP headers for stdio.
The MCP list omits session headers and environment values. A new executable needs
explicit enabling. Queue registry changes in catalog order, release the catalog
lock, then notify observers and await discovery. Cancelling a caller's wait
leaves accepted discovery under registry ownership. Replacement and shutdown
cancel and join the previous worker before releasing its resources.

## Verification

For focused Windows regressions, run the Release UI test executable separately
with `--languages`, `--settings-workflows`, `--model-context`, `--task-pickers`
and `--backup-retention`. Also run the complete window suite for Shell and MCP.

Runtime coverage includes `ScopedPreferenceTests`, `SettingsCredentialTests`,
`ProviderConnectionEditTests`, `ProviderVaultIsolationTests`, `AccountBindingTests`,
`ProviderBindingTests`, `LoopProviderBindingTests`, `ModelSelectionTests`,
`VoiceProfileEditTests`, `ShellDeviceCatalogTests`, `McpServerCatalogTests` and
`DesktopBackupTests`. Use controlled handlers and synthetic credentials. Verify a
rejected route by checking that the handler receives no request, then exercise
a valid selection with the same fixture.

See [English capitalization by UI role](operations.md#english-capitalization-by-ui-role) for the mandatory distinction between names, commands, fields and summaries.

## Windows Speech Devices

Show System Default first and then active WinMM endpoints by full Windows
friendly name. Use VoiceDropdown typography, primary ink and a supporting line for each direction. Refresh on opening each picker. Use the same selection in Speech
to Text, Text to Speech, Voice Chat and the single in-call audio menu. Store endpoint IDs locally in speechRecognitionInputDevice and
textToSpeechOutputDevice. Resolve the current driver index at open time. For the call icon, resolve the
WinMM default mapper or the selected output. Use endpoint form factor where
available and label hints for Bluetooth and legacy headsets.
Never substitute another device by index if a saved endpoint goes missing.
Present a disconnected device as unavailable, allowing an explicit switch to
System Default. Legacy input categories resolve to the prior matching endpoint
or the default until replaced. Preserve Linux capture choices.

Switching microphone during a call retires the old capture before starting
the next one, retaining mute and discarding unfinished audio. Speaker selection
applies when opening each playback stream including previews, waiting sounds,
read-aloud and spoken replies. Hardware labels are literal data in every locale.
