# Desktop chat parity

## Conversation history

The stored tree and its original trace remain the source of truth. For a provider
request, a partial answer stays on the assistant side. A stopped or failed turn
adds a user-side `generation_interrupted` notice before the next user turn or at
the end of history. Preserve separate user messages. Replay complete protocol
rounds in order. Describe damaged and interrupted tool rounds as historical
activity in prose, retaining the available input and output.

For trimming, reserve fixed instructions and tools, then round the 10% allowance
up for each atomic history unit. Keep tool calls and results together. For the
context indicator, round the message total once. Keep the image cost rule, file
availability and missing dimensions with each estimate. The legend uses the
current locale.

## Native rendering

The existing turn pager bounds history. Within a page of more than 12 rows the
window measures visible and nearby rows, retaining the positions of unloaded
rows. Keep selected rows and navigation targets mounted. Restore horizontal
positions against the same message and discard stale restoration work.

Late link definitions refresh dependent blocks without adding visible rows.
Horizontal scrolling defers a streaming redraw until the gesture ends. Publish
the latest pending content and retain formula delimiters in the selection.
New text fades in over 500 ms.

### Images, links and attachments

Chat and thought panels reserve a square up to 300 logical pixels wide for a
Markdown image. Missing images keep that height and show a neutral gray icon.
Video cards use a 16:9 frame up to 300 logical pixels wide. A preview can
request a poster. Playback requests the original. Shared model answers can use
a paired display copy without rewriting the Markdown or resolving an arbitrary
drive path. Videos do not consume picture ordinals. The viewer
can page between loaded images in the same answer. Native chat and authenticated
WebUI use the same stored snapshots. Restrict sources to public HTTP(S), authorized
Conch resources and managed media in scope. Only activate links on a click.
Dragging a selection across a link must leave it unopened.

File drops into the Windows chat use the same draft owner, epoch and attachment
delivery settings as the file picker. Keep originals in place. Prefer files when
the same drop also contains a bitmap. Leave text dragging to the editor. The
thumbnail remove control is an 18-unit circle with a centered 10-unit cross.

### Interactive HTML

The Windows renderer uses the WebView2 Runtime installed on the machine.
The app ships the SDK core and loader. A closed `html-preview` fence in a model
answer opens inline. Ordinary `html` requires Run. A live closing delimiter needs
its complete line. Search shows source. A failed preview keeps Source available.
Changing views, leaving the viewport or deactivating the window retires the
browser. Save exports the original HTML. Share copies an HTML file to the Windows
clipboard on explicit confirmation. The temporary file is removed when the
clipboard changes or the window is hidden or closed.

Clip the live browser to the 24-unit card corners. Inside a scrollable document
the browser consumes the wheel until it reaches an edge. Forward the next
vertical wheel movement to the chat. During chat scrolling, draw the captured
frame in the Avalonia layout and resume the live browser after 90 ms at rest.
Full-screen previews keep their own scrolling and an 8-unit outer inset.
Recheck the viewport after window activation and restoration. Apply the owner
palette and preferred color scheme before loading either preview. Generated
pages always deny camera, microphone and screen capture.

Each card has a new synthetic HTTPS origin. The generated frame has an opaque
origin, permits scripts and has no native bridge. The host filters resource
requests and limits static libraries and map tiles to the Android allowlist.
Only explicit HTTP or HTTPS link activation may open a system browser.
Treat allowed third-party requests as network access.

Quoted image references can use existing managed raster copies in the current
branch through the displayed message. The preview never invokes a shell.
Card-specific image URLs expire on disposal. Local image responses omit CORS
access. Exported HTML keeps the original references, which require Agora.

## Voice input and calls

Capture the draft and attachment order at the dictation send click. Verify
them again before submission. A changed draft keeps its transcript for review.
Windows stops capture on hide, minimize and navigation away from the chat.

During a call, place the seven-band spectrum between attachment and video
controls on the left and mute and hangup on the right. Mute revokes pending
transcription. Only an accepted speech turn can start reply narration.
Feed incremental and settled messages to the same per-run playback cursor.

Live vision starts off. A separate, trusted WebView2 preview lets the user
choose a camera or share a screen. Each spoken turn can attach one inline
JPEG, which becomes part of the conversation under its existing sync rules.
Do not cache frames for later turns or include desktop audio. Stop capture
when the user stops sharing, closes the preview or ends the call.

## OpenCode Account

List OpenCode Account after DeepSeek Account for new profiles and in Add
Provider. Keep existing provider order and the independent Go API key entry.
Use the system browser for device authorization, store credentials locally
with DPAPI and send model requests only to the Go inference endpoint.

## WebUI synchronization

The new-chat sync switch stays in the open menu and shows the target device.
For saved conversations, project the visible rows' delivery status independently
of the activity indicator. Generation, unread and pending interactions share one
slot. Changing the delivery glyph must keep the spinner mounted.

## Verification

Run the Release runtime tests, build the solution, then run
`dotnet run --project AgoraDesktop.UiTests -c Release --no-build` on an interactive
Windows desktop with WebView2. The UI suite uses temporary state and loopback
fixtures. It covers both window widths, real browser frames and a 301-row turn.

`EmbeddedWebUiAssetsTests` compares the embedded shared client with the sibling
Android assets when present. Set `AGORA_ANDROID_WEBUI` to compare another
checkout. A standalone checkout still checks the pinned aggregate fingerprint.
For a deliberate client update, review the Android diff, copy the shared assets,
verify the per-file comparison and update the fingerprint and source revision.
Keep the Android capability branches shared. Desktop omits the embedded-model
controls from its state.

Only the recognized legacy desktop crash envelope is retired from the pending
report slot. Preserve unknown formats. The current diagnostic stack uses whole
method frames and a bounded exception chain. Before submission, the user can
inspect and copy the exact JSON body. Include the app and OS versions,
architecture, known event tags and timestamps, and available CPU model,
logical core count and total physical RAM. Never backfill hardware on old
reports. Send only after the user explicitly chooses to submit.
