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

## Chat ownership and submission

`ChatPresentation` subscribes once per window. A read takes the pending changes
and leaves later notifications for the next pass. `ChatPath` derives the selected
branch and the visible timeline from one graph. Keep protocol rows available
for tool and media references. Use the same snapshot to decide whether a live
refresh also needs a catalog refresh.

Treat each selection as a new visit, including a return to the same chat.
`MessageBatchMount` completes only its own UI work. A failed or retired mount
releases its waiter without acknowledging the page. `MarkReadAsync` checks the
selection token inside the transaction and before commit, alongside the
conversation's data clock. Selection changes and disposal revoke that token.
Keep SQL and notifications outside the presentation lock.

`BranchCommands` and the conversation mailbox own admission. Verify the
confirmed branch, selected row and sharing scope at the write boundary.
A delayed confirmation cannot delete a replacement summary under the same
ID. Once admitted, a command can finish after navigation. Apply its visual
transition and focus only to the visit that initiated it.

`ComposerSession` binds an editor to a draft owner and epoch. Freeze the text
and ordered file selection at send. Preparation can finish for those files
while the sender waits. Recheck the source and delivery settings before
admission. Consume only the matching input after acceptance and preserve
later edits. `ComposerImports` tracks outstanding copies and preparation
separately. On shutdown, reject new work, cancel callers and drain the work
before releasing the runtime. `ComposerQueueWatch` observes one conversation
at a time and disconnects on navigation.

### Native Remote handoff

Use a verified Filo source, session, selected path and current grant. Capture the
visible manual queue before the graph read. While the mailbox is moving an item
into a run, keep its preview until that exact run is durable. A claimed item is
locked. Restore a pending item after failed admission. An idle page must never
lose both a submitted input and its queued preview.

Only advertise `removable` for an individually removable manual item. The
`queue-remove` command carries one session ID and one canonical queue ID.
Recheck admission in the mailbox. Reject duplicates, a different owner and
already claimed items. A failed removal cannot cancel the run or another item
with identical text. Keep queued attachments and edits with their own draft.

Project response actions at the same message positions as the native chat,
including stopped responses. Keep the row visible when a later turn is busy
and require a current grant before dispatch. Regeneration and sibling changes
bind the selected message and revision. Loading model choices temporarily
disables the tool menu so its entries never capture a half-loaded configuration.
Only the current load may unlock it, including empty choices and failed loads.

Reserve a head request number before reading the graph. The selected path and
streaming patch feed both the display and the native context estimator. A
history cursor cannot publish a meter. In the same scope, reuse a sample for
up to 500 ms during streaming or 30 seconds at rest. Separate run, pass,
selection, compact state and content, model, settings and idle data changes.
Coalesce duplicates, bound the cache to 32 chats and run at most two estimates
at once. Reject a late sample. A displayed compact marker retains the complete
timeline, while its detail is fetched separately for the matching revision.

Use `ReadChatHeader` for existence and `ReadChatMessage` for a known visible
conversation and one message. Both rows come from one read transaction. Missing
or hidden conversations and a missing message have distinct results. Answer
media still requires the active pair, binding, grant, local ownership and
offered occurrence. Use the full graph for branch selection, ancestry,
admission checks and context calculations.

## Native rendering

The existing turn pager bounds history. Within a page of more than 12 rows the
window measures visible and nearby rows, retaining the positions of unloaded
rows. Keep selected rows and navigation targets mounted. Restore horizontal
positions against the same message and discard stale restoration work.

`MessageViewport` owns paging, anchors and pending mounts. A search jump or
explicit tail jump cancels pending page work. `MessageLayout` discards saved
offsets on selection changes and row replacement. Recheck the mounted
control before applying a deferred measurement.

`ThreadSearchSession` owns one toolbar. Cancel its worker on query replacement,
dismissal, navigation or shutdown. Search visible answer segments in selected
path order using ordinal case-insensitive matching and UTF-16 offsets. Skip
hidden Markdown destinations and citations. Keep the original text for
painting and copying. `ThreadSearchResults` reuses an unchanged row only for
the same query, conversation, row ID, role and payload. Retrieve highlights
by row and use the path order to break ties between equally near hits.

`MarkdownDocumentParser` retains signatures for the previous reusable blocks.
Parse immutable input away from the UI thread. The active revision owns
publication, selection, horizontal gestures and the fade clock. Release
subscriptions on detachment and ignore late publications from retired views.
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

An image, video poster or browser capture belongs to its current mount.
Revalidate the source and visit after each wait, including when a recycled
row has the same name. A cancelled waiter can leave a shared download
available to other views. Resolve local links against the authorized media
root using the platform path rules and a directory boundary.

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

1. `WebBrowserSession` serializes commands through a bounded channel of 64
   items. A full channel applies backpressure. Opening a new page retires
   the previous target and resets the watch set, edit revision, displayed
   run and streaming patch base.
2. `BrowserMessagePath` projects one graph per refresh. `BrowserMessageFeed`
   advances the patch base after a successful send. For summary deletion
   and replacement, preserve the last delivered version through an appearance
   change or a watch change. Older ID-only commands work before first delivery
   on this page. Reopen and reconnect each start with a fresh delivery history.
   Apply catalog eligibility before the page limit, retaining one extra
   eligible row to detect more.
3. The current sequence scopes draft edits and attachment requests. Require
   increasing text revisions within the page. `BrowserAttachments` serializes
   uploads on the connection. While holding the draft transaction, check the
   target lifetime, owner and epoch before appending. On retirement cancel
   queued transfers and clean up rejected copies. After commit the draft
   keeps the file, even if the HTTP reply fails.
4. Stop uses the run from the last successful composer projection. Check
   explicit conversation and request IDs before advancing the action counter.
   Legacy sequence-only requests use the displayed run. Pass that identity
   directly to `StopExpectedAsync` for the mailbox check without a graph read.
5. On disconnect retire the page and cancel outstanding waits. A reconnect
   starts a fresh session. Preserve accepted draft contents and require a
   fresh projection before acting on a displayed attachment.
6. Observe queue changes on the selected mailbox, including entries added or
   removed by native and Filo clients. Retire the subscription on page change
   or disconnect. A queue-only change updates the list without advancing the
   browser's action counter. A successful browser enqueue projects the accepted
   action, cleared input and current run together. Preserve edits newer than
   the acknowledged revision and keep the current run's Stop action available
   when the draft is empty. A lost acknowledgement can restore unconfirmed
   input on reconnect. Never replay a send or deduplicate by text.

The new-chat sync switch stays in the open menu and shows the target device.
For saved conversations, project the visible rows' delivery status independently
of the activity indicator. Generation, unread and pending interactions share one
slot. Changing the delivery glyph must keep the spinner mounted.

## Verification

Run the Release runtime tests, build the solution, then run
`dotnet run --project AgoraDesktop.UiTests -c Release --no-build` on an interactive
Windows desktop with WebView2. The UI suite uses temporary state and loopback
fixtures. It covers both window widths, real browser frames and a 301-row turn.

For focused regressions run `ChatPresentationTests`, `ComposerAdmissionTests`,
`WebUiUploadTests`, `WebUiParityTests` and `WebUiPresentationTests`. The UI
runner accepts `--branch-admission`, `--chat-history` and `--markdown-parity`
as separate invocations. History covers cancellation during layout, toolbar
replacement, edited rows and switches between real conversations in the
temporary profile.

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

## Completion notifications

A compact, a replacement summary and an intermediate tool handoff settle their
own run. Only a user-facing reply reaches the native completion notification path.
The same settlement transaction records `silentCompletion` in the run payload
when applicable, retaining other fields. The Remote list and status endpoints read
it with that completed run ID in one snapshot. The next turn may already be active.
Ordinary and older records default to normal notification handling. Keep question
and approval alerts, unread markers, the stop receipt, scheduler wakeup and queue
drain independent of this flag.
