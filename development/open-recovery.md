# Recovery on explicit conversation open

## Behavior and compatibility

Desktop follows Android ConversationOpenRecovery. A cold start, listing or a
background refresh does not enumerate or settle abandoned runs. The process
catalog reports active owners only. Native and WebUI selection validate the
selected conversation first. A Remote head page is the corresponding open
boundary. Older history pages do not recover work.

Only expand from a visible root or its proven direct child to the other direct
children. Opening a child leaves its parent's Run alone. Never depend on the
current tool toggle. Walk one child at a time without creating child mailboxes.
Cancellation stops the walk. A failed child transaction must roll back and leave
the selected view and the other children usable. A selected-owner failure
propagates. No recovery may execute tools, start generation, or replay delivery.

## Integration and invariants

- RuntimeHost coordinates the existing session registry and agent reservations.
  An existing session serializes the decision with admission. Recheck a missing
  session at the storage boundary. Skip live, queued or delegated ownership.
- The storage recovery capability reads family IDs and validates selected and
  target membership within each repair transaction. Only an exact live Run,
  current pass and prior status may be stopped with ProcessRecovered. Use
  ordinary recovery semantics for the message tail and incomplete tools.
- Update a child status cache only. A fresh interruption forces failed.
  Otherwise require a unique latest ordinary terminal Run, consistent final
  model row and proven ordering against any cached result. Preserve synthetic
  failures without ordering evidence. Keep result ID, body and delivery receipt
  intact. A repeat open without a change must not publish a write.
- Existing completion callbacks still deliver newly produced results. Opening
  a graph itself never sends pending results.

## Verification

Seed isolated SQLite profiles with two families, active and stopping Runs,
synthetic status and prior receipts. Compare cold start, explicit parent and
child opens, WebUI, Remote, repeated reads and cancellation. Include ownership
during admission, stale membership, a forced rollback in one sibling and
duplicate open. Verify exact changed rows and no delivery or provider call.
Follow [loop parity](agent-loop-parity.md) and the [interface guide](interfaces.md).
