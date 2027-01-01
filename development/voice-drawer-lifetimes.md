# Window voice and navigation lifetimes

The window composes each owner once. Keep control names, automation labels, menu
ordering, shortcut behavior and all composer admission rules stable. The window
now delegates voice, drawer, task, prompt, appearance, peer and composer menu
behavior to their respective owners.

## Voice

- VoiceControls owns the two bars, one shared device session, speech reader and
  visibility listener. Hiding or minimizing stops any capture, reading and preview.
  Closing revokes the lease before disposing the bars, then awaits driver release.
  Preserve error aggregation during exit and allow a repeated close.
- VoiceInputBar keeps one level per 70 ms across the widest composer. Draw at
  five logical pixels per sample within the actual meter bounds. Use quiet dots
  for time before capture, never samples from a previous recording. Freeze the
  current trace during transcription. Clear it on collapse or reversal into a
  new session, before waiting for the device. Exercise both widths in VoiceBarTests.
- VoiceConversation owns exactly one pending or active call. Its page snapshot
  is read on the UI thread. Capture the mounted editor before waiting for the
  device. Recheck configuration, queue, live run and editor after profile lookup.
  All callbacks capture their own call and cancellation token. Clear notification
  suppression and release the device even when startup fails.
- Revalidate the draft after stopping an interrupted run, reloading, capturing
  vision and freezing attachments. A stale page, changed model, changed shared
  destination, changed text or changed attachment selection invalidates the turn.
  Do not apply the pre-submit busy check to the submission's own freeze.
- Read-aloud buttons bind to the message payload and selection epoch. Refresh
  mounted actions only. The common send button still prioritizes connection,
  call end, dictation, empty voice entry, then ordinary send or stop.

## Navigation

- ConversationDrawer owns virtual row identity, pinned ordering and focus.
  Use the current catalog on activation. Refresh sync and approval labels when
  the viewport changes. Keep Home/End and directional focus out of search.
- DrawerHistory owns query cancellation, the 200 ms delay and revision-keyed
  results. Replacing a query, clearing search and closing the window cancel
  outstanding work. A late completion must never replace the current results.
  Keep at most two snippets per conversation and include title-only matches.
- DrawerView mounts search and catalog rows through the same viewport.
  DrawerTitles cancels automatic and manual title generation on close.
  DrawerCommands owns optimistic pin and rename, and local
  deletion with the current submission guard. DrawerDialogs handles menus, peer
  trash, cover animation, retry and focus. Recheck sharing on confirmation.
  Archive deletion keeps its direct guarded path without another dialog.
- WelcomePresentation owns the timer and first-show state. Changing language,
  hiding or closing stops animation. Reduced motion keeps the full line visible.

## Scheduled task navigation

TaskNavigation binds the task workspace to the active settings page. Only the
tasks category may render or open a task. A detached or closing page cannot
open an editor. Keep task-editor prompt selection on the shared prompt picker.
Close settings before opening a task's chat. History deletion uses the same
peer-aware confirmation as the drawer. Task navigation must not own the
scheduler, its writes, or a second copy of the current page.

## Shared prompt and dialog flow

Chat and scheduled-task pickers use SystemPromptPicker. On every opening it
reads the current catalog and global default. A successful creation selects the
new prompt in a fresh chooser and still requires Save to apply it to a chat or
task. Cancel dismisses without applying. Save is single-flight. An apply failure
keeps the chooser open, restores its controls, shows the error and allows retry.

PageDialogs owns the active modal, focus restoration and delayed attachment
editor handoff. Call OpenAsync directly and compare Current when an asynchronous
operation must stay attached to its original modal. The editor callback is
resolved only after dismissal. Settings confirmations keep their caller-supplied
presenter when one is provided.

## Appearance, peer session and composer menus

WindowAppearance owns theme subscription and palette updates. WindowLanguage
owns language labels and focus restoration.
A language change refreshes the current drawer and model before rebuilding the
settings page at its original offset. Changes to reduced motion and markdown
must reach existing rows. Do not remount the chat or replace its selection.

PeerNavigation is scoped to one window. Preserve lazy initialization of the
peer service and conversation actions. Peer notifications post back to the UI
dispatcher. Only refresh a live sync page and only update currently mounted
drawer rows. Exit awaits the existing peer session, never a replacement.

ComposerToolMenu and ComposerModelMenu capture their opening page. Recheck async model
selection against the current overlay and owner. Preserve provider-specific
thinking, service-tier, search and shell switches. The locked thinking switch
must not disable a separate effort editor. Dismiss advanced settings back to the
same conversation before refreshing context. ToolCapsule is a standalone
control, so its source file follows the type name.

## Verification

Use a private Release output tree. Run voice lease and interruption tests, title
and history tests, then the desktop fixture with temporary data at wide and
compact widths. Check stale search completion, pin ordering, voice actions,
selection and close while work is pending. No production audio or chat data
is required.

Run these groups sequentially on an interactive desktop from the repository root.

```powershell
$out = Join-Path $env:TEMP ("agora-ui-" + [guid]::NewGuid())
dotnet build AgoraDesktop.UiTests -c Release --artifacts-path $out
if ($LASTEXITCODE) { throw "UI fixture build failed" }
$fixture = Join-Path $out "bin/AgoraDesktop.UiTests/release/AgoraDesktop.UiTests.dll"
foreach ($group in 'voice-drawer','task-pickers','settings-workflows','languages','peer-list','thinking-switch','model-context') {
    dotnet $fixture "--$group"
    if ($LASTEXITCODE) { throw "UI fixture failed in $group" }
}
```

VoiceDrawerTests holds the first query open while repeating the same text,
then releases it after newer results mount. It checks cancellation on clear
and close, a pending title at exit, selection changes during delete and the
difference between an interrupted run and a frozen submission. The dialog
fixture covers Cancel, Create, repeated Save, a failed assignment and retry.
Use VoiceLifecycleTests for late device callbacks without a live microphone.
