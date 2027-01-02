# Desktop integration contracts

Read the [workflow](README.md) before choosing a route. Use [interfaces](interfaces.md) for source owners and [parity](cross-client-parity.md) for shared behavior.

## Shell Ownership And Verification

Local execution uses the current ordinary user and
never elevates automatically. Wait expiry retains the same job; Run Stop cancels
foreground jobs still owned by it. Explicit background jobs are independent and
remain inspectable/stoppable through job APIs. App Exit ends local jobs but does
not automatically stop remote Conch jobs. Confirmation uses the existing switch,
authorization dialog and per-session server trust, not an unconditional prompt.

Implement and qualify network protocols using controlled local test servers and
synthetic credentials first. Real Provider/MCP/Conch verification requires separate
authorization for the precise target and credentials; never read existing keys or
make paid/live-device requests merely because runtime migration is requested.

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

## Stdio MCP transport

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

## Conversation Loop controls

Manual chats retain Task and Loop controls when both automation switches allow them. Scheduled
Tasks get none; a Loop receives only `loop_status` and `loop_stop` in this group. Bind them to
the claimed cycle. Never stop a newer timer or interrupt the current generation. The read-only
`loop_status` takes `{}`. Return `active` for future scheduling and `running` for a claimed
turn, including a final inactive cycle. Both are false without a timer. For a saved timer include
`cycle_count` (claims), `max_cycles`, `interval_seconds`, the effective `prompt` and `next_fire_at`
(Unix milliseconds, provisional while running, null when inactive). Preserve active-only composer UI.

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
