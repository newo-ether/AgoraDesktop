# Native chat context

## What the user sees

The composer ring, its accessible label, the title subtitle and the open
context menu show one estimate. The subtitle needs a title and a positive
token count. With no estimate the ring is empty. Clicking it still opens the
budget breakdown using the runtime's zero-usage estimate. A new estimate
updates that menu in place. Losing the estimate or switching chats closes it.

Each committed selection starts a fresh visit, even when returning to the
same ID. Clear the old usage and dimming immediately, before loading the
model or mounting new rows. A pending navigation that leaves the old chat
visible keeps that visit until the switch commits.

Use the displayed graph, including text from streaming checkpoints, when it
belongs to the selected chat. Fall back to the runtime's durable read for a
missing or unrelated graph. During live generation, sample at most once per
500 ms within a visit. A skipped checkpoint leaves the pending read alone.
The first estimate after selection or model availability and the settled
graph can refresh immediately.

Visualize Context Rollout uses the existing request compiler's retained
message IDs. Keep live rows and rows without a projection fully opaque.
Dim excluded content to 0.38 with the existing 240 ms transition and respect
reduced motion. Keep user hover controls outside the fade. Remounting rows
or changing appearance reuses the current result.

## Ownership and integration

* The window creates one `ContextPresentation` and calls `Select` alongside
  `ChatPresentation.Select` when committing a visit. The window keeps
  navigation, Avalonia controls, localization, focus, animation and overlay
  dismissal. It calls `Dispose` when detaching runtime observers on exit or
  window close. Hiding to the tray leaves the visit active.
* Model, settings and graph changes call `RefreshAsync` with the current
  configuration, display graph and monotonic time in milliseconds. Call
  selection, refresh and disposal on the UI thread. The presentation owns
  sampling, cancellation and publication. It exposes `Usage` and `Retained`
  together and requests a repaint on the calling context. A visit reset
  skips animation.
* Inject `EstimateContextAsync`, `ReadContextOptions` and
  `RetainedContextMessageIdsAsync` from the existing runtime. Estimate on a
  worker and read retained IDs only when visualization is enabled. The
  runtime continues to own pricing, trimming, settings and storage. No
  provider request, additional subscription or background timer is needed.
* A replacement request, selection or disposal revokes the outstanding
  request before it can publish. Check request identity for success and
  failure, even when the worker ignores cancellation. Each worker releases
  its own cancellation source after it settles. Missing configuration or a
  current failure clears usage and dimming. A late failure leaves the newer
  result untouched.

## Verification

Run `dotnet run --project AgoraDesktop.UiTests -c Release -- --context-presentation`
for controlled reads, visit changes, cancellation and sampling without a
desktop. On Windows, run the same project with `--model-context` to check
actual composer updates with both window widths and languages. See also
[chat selection and submission](desktop-parity.md#chat-ownership-and-submission).
