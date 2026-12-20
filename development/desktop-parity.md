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

### Interactive HTML

The Windows renderer uses the WebView2 Runtime installed on the machine.
The app ships the SDK core and loader. A closed `html-preview` fence in a model
answer opens inline. Ordinary `html` requires Run. A live closing delimiter needs
its complete line. Search shows source. A failed preview keeps Source available.
Changing views, leaving the viewport or deactivating the window retires the
browser. Save exports the original HTML. Share copies an HTML file to the Windows
clipboard on explicit confirmation. The temporary file is removed when the
clipboard changes or the window is hidden or closed.

Each card has a new synthetic HTTPS origin. The generated frame has an opaque
origin, permits scripts and has no native bridge. The host filters resource
requests and limits static libraries and map tiles to the Android allowlist.
Only explicit HTTP or HTTPS link activation may open a system browser.
Treat allowed third-party requests as network access.

Quoted image references can use existing managed raster copies in the current
branch through the displayed message. The preview never invokes a shell.
Card-specific image URLs expire on disposal. Local image responses omit CORS
access. Exported HTML keeps the original references, which require Agora.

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
method frames and a bounded exception chain.
