# Browser protocol and socket ownership

## Behavior to preserve

One authenticated browser socket has one actor. Commands, invalidations and
search results enter its bounded inbox. Maintain the existing JSON names,
missing-field rules, path and attachment indexes, and Android WebUI semantics.
The actor publishes frames in order. A failed write never records a displayed
attachment or permits a subsequent action against an unseen row.

An open retires the previous draft, cancels local search, rechecks recovery,
resets page-only state and emits the opened frame before refreshing. The
refresh closure reuses the projected model, controls and graph while reading
the current draft, queue and revision. The queue subscription precedes its
first read. The path and visible bodies precede the read receipt. Disconnect
retires uploads and workers while admitted turns keep their own lifetime.

## Extension points

- [WebBrowserSession](../Agora.Execution/WebUi/WebBrowserSession.cs) owns
  command ordering, cancellation, subscriptions, current scope, displayed
  identities, publication, settlement and cleanup. Pass an immutable view of
  the current connection, target and sequence to command handlers. Never
  start a second socket writer or expose mutable actor fields.
- [Search](../Agora.Execution/WebUi/WebBrowserSearch.cs) consumes ordered
  selected text. Global and per-chat searches have independent latest-only
  workers. Workers return results to the inbox. The actor drops cancelled or
  mismatched results and emits the searching frame before publishing hits.
- [Messages](../Agora.Execution/WebUi/WebBrowserMessages.cs) keep raw text
  distinct from rendered data. [Timeline](../Agora.Execution/WebUi/WebBrowserTimeline.cs)
  owns segment grouping and detail indexes. Use the shared tool, citation and
  presentation rules. [Media](../Agora.Execution/WebUi/WebUiMedia.cs) resolves
  the same occurrence indexes as the history projection. Only the existing
  authenticated route can serve a managed file.
- [State](../Agora.Execution/WebUi/WebBrowserState.cs) projects display,
  catalog and composer options. [Attachments](../Agora.Execution/WebUi/WebBrowserAttachments.cs)
  map draft IDs and staging state. The actor keeps the mutable upload target.
- [Interactions](../Agora.Execution/WebUi/WebBrowserActions.cs) bind shell
  approvals to the displayed request and sequence. [Deletion](../Agora.Execution/WebUi/WebConversationDeletes.cs)
  rechecks the one-use offer, conversation and pairing before applying a
  decision. Session tool switches must match the latest displayed catalog.
  No failed lookup may fall back to a less restrictive operation.

## Verification

Run the WebUi, browser, tool card and citation tests with synthetic profiles.
Check stale watch and search results, reconnect and backpressure, upload
cancellation, queue updates, stale challenges, display labels, citation offsets
and media indexes. Compare the declaration inventory and update the main
architecture map when adding or moving an owner.
