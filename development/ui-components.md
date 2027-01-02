# Desktop UI components

Linux caption controls use the three managed buttons in ClientWindowFrame
under Wayland and XWayland. On X11 only, LinuxWindowControls may host the
GTK child. The managed controls remain available if the helper exits.
Verify placement and close behavior with `--linux-caption`.

Use this guide when adding a page, choosing a control or changing a shared
template. The user should recognize the same action by its appearance,
keyboard behavior and result everywhere it occurs. A failed save keeps the
draft available for correction. Cancelling a dialog leaves the saved value
alone. Switching pages retires the old page's input and focus callbacks.

## Before any UI change

This applies to new screens, small fixes, state changes, popups, and shared WebUI.
Before writing UI code, record these decisions in the owning feature or page contract.
For a small fix, link the existing rule and describe just the intended difference.

1. **Interaction.** Trace the user's route from entry to completion. Specify what each action
   does, which controls are available, what stays visible, and how focus, Back, cancel, retry
   and dismissal work. Include pending, empty, failed and restored states when applicable.
2. **Layout.** Choose an approved screen in the app for comparison. Sketch or describe the
   content hierarchy, grouping, alignment, action placement, spacing and responsive behavior.
   Resolve long translations, larger text, keyboard insets and narrow widths before coding.
3. **Appearance and motion.** Match the reference's typography, visual hierarchy, colors,
   icon sizes, corner shapes, highlights and transition behavior. Define which elements stay
   anchored while state changes. Keep input responsive, avoid jumps, clipping and stale frames,
   and honor reduced motion.
4. **Reuse.** Search this catalog and the existing screens for the same interaction. Use the
   shared component first. When a screen-local control fits another surface, extract the common
   layout, styling, interaction and accessibility behavior into the shared UI layer and migrate
   both callers together. Keep feature decisions and data with each caller. Prefer a small variant
   or content slot over a second implementation. Record the concrete constraint for any exception.

**Unavailable settings switches.** Keep the card surface, leading icon, title and
supporting text at their normal theme colors and opacity. Only the switch track
and thumb use disabled colors. Keep one accessible switch for the row. When
unavailable, block activation from the row, keyboard and assistive actions.
Never dim the card or its content to convey switch availability. Verify both
themes, including the reason for unavailability and recovery.

Before committing, compare the changed view with its reference, including the transition into
and out of each changed state. Exercise the original and new callers of an extracted control.
Check both themes, supported inputs, sizing, localization and accessibility. Record actual
results and any visual checks still pending in [the closeout](operations.md#required-closeout-for-every-task).

## Find the existing surface

Paths below start at [AgoraDesktop](../AgoraDesktop/). Use the
[native control names](native-ui-naming.md) in code and XAML. Keep existing
automation names, resource keys and persisted identifiers stable.

| Destination | Start here | Reuse |
| --- | --- | --- |
| Window and navigation | `Shell/MainWindow.axaml`, `Chat/Navigation/` | `DrawerList`, `ConversationRow`, `ConversationSearchBar`, `ChatTitleCapsule` and `ConversationCover`. Keep the persistent rail above 960 logical pixels and the drawer with scrim below it or at 960. |
| Chat history and thread search | `Chat/Messages/`, `Chat/Navigation/ThreadSearchSession.cs`, `Markdown/MarkdownView.cs` | `MessageEntrance`, `UserMessagePanel`, `AssistantActionRow`, `BranchSelector`, `MessageInfoGroup`, `SearchableTextBlock`. Let `MessageScrollController` own scrolling and `MessageLayout` own mounted rows. |
| Composer, model and context | `Chat/Composer/`, `Chat/ContextUsageMenu.cs` | `ChatComposer`, `ComposerQueue`, `ComposerModelSlot`, `ComposerAttachmentTile`, `MaterialCircularProgress`, `ContextUsageMenu`. Bind the ring, title and menu to [one estimate](context-presentation.md). |
| Tool choices, questions and voice | `Chat/Interactions/`, `Chat/Voice/`, `Controls/Voice/` | `ComposerToolsRow`, `InteractionCardPanel`, `InteractionPages`, `ChatDetailSheet`, `VoiceSpectrum`. Bind actions to the current question or call. |
| Media preview | `Media/`, `Chat/Composer/AttachmentEditor.cs` | `AttachmentPreviewImage`, `AttachmentViewer`, `AttachmentVideoPlayer`. Preserve the editor beneath a preview. Release playback when the view closes. |
| Tasks | `Tasks/ScheduledTaskList.cs`, `TaskEditor.cs`, `TaskScheduleEditor.cs` in the same folder | Use the settings page stack, `MaterialPickers` and `MaterialModelChoice`. Keep unsaved scheduling choices in the editor draft. |

Chat follows [desktop chat parity](desktop-parity.md). Settings follows the
Android settings structure and [desktop editor rules](desktop-settings.md).
Both use the same palette, icon and interaction primitives. Keep Settings in
the application window. Preserve the active editor when its navigation pane
appears at 840 logical pixels.

### Settings destinations

Register source labels, category and icon in
[`DesktopSettingsCategory`](../AgoraDesktop/Settings/DesktopSettingsCategory.cs).
Route through `Settings/MainWindow.Settings.cs`. The table uses paths relative
to `Settings/` and groups pages by what they share.

| Pages | Existing page or editor | Component pattern |
| --- | --- | --- |
| Providers, Models | `Providers/ProviderCatalogSettings.cs`, `DesktopProviderEditor`, `ModelSettings`, `ModelEditor` | Grouped connection rows, named key fields, search and model groups. Keep user aliases literal and identities separate. |
| System Prompts, Memory, Skills | `Prompts/PromptSettings.cs`, `DesktopPromptEditor`, `InstructionSettings` | Preview rows, guarded editors and explicit Save. Preserve multiline text and insertion order. |
| Generation, Context, Title Generation, Notifications | `GenerationSettings.cs`, `ThinkingControls.cs`, `ContextSettings.cs`, `TitleSettings.cs`, `../Shell/MainWindow.Shell.cs` | Labeled sliders, dependent reveals, model radio choices, prompt previews and independent switches. |
| Image Transcription, Image Generation, Voice | `ImageSettings.cs`, `SettingsModelPicker.cs`, `Voice/VoiceSettings.cs` | Use the model picker for filtered or multiple models. Keep voice profile edits and preview actions in the voice editor. |
| Web Search, Conversation Search, Interaction | `WebSearchSettings.cs`, `ConversationSearchSettings.cs`, `InteractionSettings.cs` | Group access controls separately from numeric limits. Show the unit beside each current value. |
| Shell, MCP, Automation, Plan, Subagents | `ShellSettings.cs`, `McpSettings.cs`, `AutomationSettings.cs`, `AgentSettings.cs` | Distinguish global switches from individual devices, server rows and editable limits. Use the existing navigation guard on dirty editors. |
| Proxy, WebUI, Remote, Device Sync | `ProxySettings.cs`, `WebUiSettings.cs`, `Remote/RemoteSettings.cs`, `PeerNavigation.cs` and `PeerWindowSession.cs` | Use masked fields for secrets, a status row for a service and separate controls for connection, pairing and permission. |
| Data Control, Usage | `StorageSettings.cs`, `BackupSettingsSection.cs`, `UsageSettings.cs`, `UsageCharts.cs` | Keep file pickers and progress with the archive owner. Distinguish loading, empty reports and failures. |
| Appearance, Language, About | `AppearanceSettings.cs`, `LanguageSettings.cs`, `AboutSettings.cs` | Apply immediate preferences on selection. Rebuild localized content on a language change. Use the live-headline row for update status. |

## Choose a shared control

Start in [Controls/Material](../AgoraDesktop/Controls/Material/). Compose
the existing factories first. When multiple pages repeat the same gesture,
layout and accessibility behavior, add a method to the control that owns it.
Keep differing validation, permissions, save timing and errors at the call
site. A new control is useful when the interaction needs its own measurement,
painting, input handling or lifetime. Keep a feature-specific layout beside
its feature until another consumer needs the same behavior.

| Need | API and contract |
| --- | --- |
| Settings page | `DesktopSettingsShell` and `DesktopSettingsNavigation` own the stack. Set the content width on each `DesktopSettingsPage` so both pages keep their layout throughout a fade. Add groups to `DesktopSettingsPage.Body`. Use `HeaderActions` for page actions and the existing Back path for Escape. |
| Grouped list | `DesktopSettingsPage.Group` supplies the heading, 24-unit outer corners, 5-unit inner corners and 2-unit row spacing. Use `Row` for navigation, `Information` for read-only details, `Empty` for an inert placeholder, `Add` for creation and `PromptRow` for a two-line preview. |
| Boolean preference | Use `SettingsChanges.Switch` for a `SettingToggle`. Use `DesktopSettingsPage.SwitchAsync` for a custom operation. `MaterialControls.BindSwitch` gives one accessible row the click and reads back the accepted state. `MaterialSwitch` draws the indicator. |
| Choice | `MaterialRadioButton` for one choice, `MaterialCheckBox` for multiple. Use `MaterialModelChoice.Radio`, `Check` and `AddList` for all model dialogs (task, default, title, compact, image, transcription and subagent). Use the same full-width 64 px minimum row, 16/24 model name, 11/16 muted provider, and 48 px minimum for a one-line fallback. Wrap long names. Single choices use Cancel and multiple choices use Cancel and Add. Keep identities separate from labels and use `MenuItem` in menus. |
| Text | `MaterialFields.Input` with `LabeledInput` or `Row` and `Outlined` for settings. `MaterialControls.TextField` supports multiline dialogs. Use `CredentialField` for vault-backed settings and `Outlined(..., secret: true)` to mask and re-mask on detach. |
| Numbers | `DesktopSettingsSlider` supplies the heading, value, optional Reset and commit handling. For a specialized layout, use `MaterialRangeSlider` and the gesture binding below. Keep explicit-save dialogs in draft mode. |
| Actions and messages | Use `MaterialControls.IconButton` with a translated accessible name. Use `SettingsControls.Action` or `More` for settings glyphs. Use `ISettingsSurface.Notice` for transient feedback and inline errors for input the user must correct. |
| Overlay | Use `ISettingsSurface.ShowMenu` with `MaterialMenuItem` for anchored commands, `MaterialBottomSheet` for options, `ChatDetailSheet` for resizable chat detail and `MaterialPageDialog` for a modal editor. Prefer `SettingsConfirmation.Destructive` for a standard destructive confirmation. |

### Settings composition

Pass source strings to `Group`, `Switch` and `DialogAction`. Pass display
strings to `Row` and the dialog heading. Translate static labels via `UiText`
and leave filenames, user text, aliases and endpoint names literal.

```csharp
var access = SettingsChanges.Switch("AccessPastConversations",
    "Access Past Conversations", "Allow the model to search conversation history",
    SettingsSymbols.Message, preferences.Access, surface, page, surface.ToolsChanged);
page.Body.Children.Add(DesktopSettingsPage.Group("Access", access));
```

### Modal actions

Add content first. Call `MaterialPageDialog.AddActions(cancelName, primary,
cancelText)` once. It returns the Cancel button for focus or busy-state control.
The primary button is optional. It follows Cancel and retains its existing
`IsDefault` value. Adding actions never assigns an Enter shortcut. Cancel,
Escape and outside dismissal return null through the same guarded dismissal.
Explicit acceptance belongs to the page. For destructive actions focus
Cancel. For new editors focus the first field.
Use a custom footer only when the dialog has a distinct action layout.

```csharp
var dialog = new MaterialPageDialog(UiText.Get(title), surface.ReducedMotion);
dialog.Section.Children.Add(message);
var confirm = MaterialControls.DialogAction("Delete", "ConfirmPromptDelete");
confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
confirm.Click += (_, _) => dialog.Dismiss("delete");
var cancel = dialog.AddActions("CancelPromptDelete", confirm);
if (await surface.ShowAsync(dialog, cancel) == "delete" && surface.IsCurrent(page))
    await DeleteSelectedAsync();
```

Capture the target before showing the dialog and verify its revision at
the write boundary. When saving inside the dialog, keep it open on failure.
During a non-dismissible save, disable the actions and set `CanDismiss` to
false. Restore both on failure. Keep the overlay mounted through exit motion.

### Slider feedback and commitment

```csharp
Feedback();
slider.ValueChanged += (_, _) => Feedback();
slider.BindCommit(Commit);
```

Bind once during construction. `BindCommit(Action)` observes handled pointer
release, key release and focus loss. More than one event can finish a gesture.
The caller compares the displayed value to the saved value or consumes its
pending flag before writing. Reject a stale page, restore rejected values and
show the error. Playback seeking and unsaved dialog edits have separate
lifetimes and keep their own event handlers.

## Define and review a custom control

1. Describe the user interaction and failure states first. Specify input
   types, units, defaults, output events and ownership in the feature
   contract. Give the control narrow values and callbacks. Keep storage,
   credentials and runtime access with their existing owners.
2. Use one hand-written type in one file. Use `Material` for a reusable
   design control and a role name for a feature control. Check
   [extension rules](extension-guide.md) before adding a new API.
3. Use [MaterialStyles.axaml](../AgoraDesktop/Styles/MaterialStyles.axaml)
   for base templates and [MaterialVariants.axaml](../AgoraDesktop/Styles/MaterialVariants.axaml)
   for reusable variants. Bind palette roles dynamically. Use `Surface` or
   `SurfaceContainer` behind content, `OnSurface` for text, `Muted` for
   secondary text, `Primary` for emphasis and `Error` for failures. Use
   `MaterialIcon` with geometry from `Theming/RoundedIcons.cs` when available.
4. Reuse the input base in `MaterialInputs.cs`. Preserve keyboard activation,
   Tab order, visible focus and a localized automation name even when the
   control only shows an icon. Keep disabled actions inert. Let `TouchFeedback`
   handle hover and press. Avoid stacking a second ripple on the same target.
5. Keep one owner for each clock, pointer capture and subscription. Use
   `Controls/Motion/MaterialPageFade.cs` for navigation and `FrameTimer` for
   frame work. Honor reduced motion, release capture and stop work on detach.
   Ignore late results from a previous visit, row or dialog.
6. Add a focused test to `AgoraDesktop.UiTests` and update this catalog.
   Exercise normal, selected, disabled, loading, empty, invalid and rejected
   states where applicable. Check keyboard and pointer paths, dismissal,
   focus return, repeated gestures, localization, narrow and wide layouts,
   theme changes and reduced motion. Verify saved state and command count.

## Verification

Run the [baseline](verify-baseline.ps1). On a Windows desktop, run
`dotnet run --project AgoraDesktop.UiTests -c Release -- --model-context`
for controls and the model editor at 1280 and 480 logical pixels. Use
`--provider-waits` for credential dialogs, `--task-pickers` for scheduling
or `--chat-history` for navigation and mounted rows. Run the complete suite
for shared styles. Report physical-input and platform checks separately.

## Message and interaction ownership

- Use one MountedMessages per chat window. MessageLayout decides what to mount.
  Retire subscriptions and media when evicting a row, keep expansion history
  until the conversation changes and transfer row identity on promotion.
- Build shared question and approval chrome through InteractionCard.Create.
  Supply the header, content, actions, pending and folded state, motion policy
  and fold callback. Resolve authorization in the conversation owner.
- Use MaterialIcon.Create with shared geometry and the requested size. Allow
  inherited foreground so themes and disabled state work across controls.
- Give ToolDetailPanel callbacks for media, links and notices. Patch its
  independent sections to preserve selection, image loading and scrolling.
- Use [MarkdownView](avalonia-long-traces.md) for streaming responses. Retain
  the same view for a row and segment and release its work on eviction.

## Per-window feature lifetimes

Separate each page presenter from MainWindow. Give it the controls it owns,
the narrow operation it invokes and a current selection or lifetime check.
A controller must not reach into a window to read arbitrary private state.
Retire interaction drafts with their request, stop timers and subscriptions on
close, preserve modal ordering, and recheck conversation identity after waits.
Keep application operations in the runtime or command owner. View construction
and animation remain local to the page. Avoid static mutable window state.
The history, prompt, approval, settings, overlay and voice window tests must
continue to observe the same controls, request ordering and navigation.

| Interaction | Owner | What stays stable |
| --- | --- | --- |
| Task, goal and subagent controls | ConversationCapsules and LoopBackdrop | Keep one slot each for Todo and Goal. Disable the outgoing plan immediately and finish its 180 ms fade before mounting the latest owner. Retain keyed Subagents across family navigation. Preserve progress, timer disposal and delayed click guards. |
| Approval, questions and text drafts | ConversationPrompts | Request identity across refresh, dismissal and attachment changes |
| Tool details, citations and HTML | SegmentDetails, CitationPresenter and HtmlPreviewActions | Reading position, media callbacks, safe URL policy and clipboard ownership |
| Selecting a model or editing tools | ChatModelSelection and SessionToolPanels | Only the active visit can apply an asynchronous result |
| Search, attachments and conversation transfer | ThreadSearchPresenter, AttachmentEditor and ConversationTransfers | Reading anchor, editor return path and original conversation identity |
| Context and message actions | PageMenus, PageDialogs, MessageDialogs and ManualCompaction | Focus, modal order and selected row revision |

Use the [binding guide](interfaces.md#binding-a-new-operation) before introducing
another callback. Verify at narrow and wide window sizes. Delay a response,
switch away and reopen the same identity. An old result cannot modify the new
visit. During streaming, update the selected detail in place.

## Attachment, input and overlay ownership

The media presenter owns the active viewer and restores its parent dialog after
release. Opening a Markdown link must check the current visit, source binding,
message lineage and cancellation before and after asynchronous work. Preserve
the document offset for videos and streamed answers. Input import captures the
composer owner before a file picker, drop or clipboard read. Revalidate on
completion. Never forward a stale paste to the newly selected conversation.
Dialogs own submission and focus, including prompt selection. Preserve the
original release order, insertion points, motion settings and keyboard access.
Keep XAML bindings in the generated view and place stateful features behind
narrow presenters. Verify both widths and actions after navigation and closure.

### Reading position and timeline

Keep page selection, branch transitions and the viewport lifetime together at
window composition. Scroll affordances own their timers, direction hysteresis
and visual masks. Sample the live conversation and motion flags at event time,
never at construction. Drawer fades are independent of message paging.
Message rows read the selected branch and current appearance at render time.
Keep disclosure keys, retry reuse and stream-tail updates scoped to a window.
Validate navigation, inherited focus, expanded composer insets, switching
during a stream, release on close and scroll-to-bottom at both window widths.

## Localization acceptance

Follow [localization before commit](operations.md#localization-before-commit)
for every new or revised component, its consumers and shared WebUI.

### Live vision

VoicePreviewWindow owns the undecorated Material surface, draggable heading and
close action. The trusted WebView stays below the heading, uses the bundled font
and grants no additional source permissions. Linux uses the same host with its
native source picker. Closing and stopping release the same capture lifetime.

### Recording history

Only recorded samples occupy the composer history. Reserve timer width before drawing,
enter each sample at the right edge and advance old bars left on the capture clock.
Resize without stretching time. Keep the call spectrum separate.

### Voice Device Controls

During calls the top-right New Chat slot crossfades to CallAudioButton.
More and the drawer stay fixed. The one menu groups checked outputs before inputs.
Only the active layer accepts keyboard and pointer input. MaterialMenuItem
supports WrapLabel for long literal device names and automatic row height.
Verify the default first, matching direction, narrow layouts and stale callbacks.
