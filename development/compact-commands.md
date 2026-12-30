# Compact commands

## What the user sees

Compact adds a summary on the selected path. It keeps the original messages
and the conversation model. Manual Compact works even when the requested
verbatim suffix covers the whole turn. Automatic Compact needs a prefix to
summarize. It respects the context threshold and keeps tool rounds together.
Only a successful summary becomes a context boundary. A failed or stopped
summary leaves pending guidance queued. [Completion notifications](desktop-parity.md#completion-notifications)
remain silent for summary runs.

Recompact replaces the chosen marker in place with a new run. Delete removes
just that marker and reconnects its descendants. A stale confirmation cannot
affect a replacement with the same message ID. Remote offers Delete for a
selected, settled marker and Regenerate when a model is available. Regenerate
uses the saved Compact settings. Neither operation offers branch actions.

## Command API

- Native and WebUI callers use `DesktopRuntime.CompactAsync` and
  `DesktopRuntime.DeleteCompactAsync`. Pass the exact displayed `StoredMessage`
  as `expectedReplacement` or `expected` when acting on a marker. A local
  ID-only delete reads that one row inside the mailbox.
- `DesktopRuntime.Compaction` supplies one internal `CompactCommands` instance.
  `PrepareAsync` returns a `PreparedGuidance` or null when no run is eligible.
  It captures the boundary, expected selections, optional replacement, plan,
  retained text and provider capacity before any mutation. Same-model tool
  definitions may contribute to the request. Tool execution stays disabled.
  `DeleteAsync` admits a local deletion through the idle conversation mailbox.
- `FiloSession.MessageActionAsync` verifies the visible row, advertised action
  and message grant. It passes a `RemoteCompactTarget` containing that row,
  the graph revision and the live ownership check to
  `CompactCommands.RecompactRemoteAsync` or `CompactCommands.DeleteRemoteAsync`.
  These commands require all three inputs. The separate Remote `compact`
  action continues to create a new summary through `CompactAsync`.

## Admission and persistence

The runtime supplies storage, the conversation host, generation and focused
configuration readers. Ordinary sends use `ConversationRuntime.SendAsync`.
`PrepareAutomaticCompactAsync` shares `PrepareAsync` with manual commands.
The automatic tool handoff alone may prepare across a live run at an explicit
message boundary. The existing queue and tool handoff still control admission.

Both Remote marker commands enter `MutateIdleGraphAsync` after preparation.
Reject a live run or any pending guidance. Inside the mailbox, recheck
`ChatPath.CheckRevision` and connection ownership immediately before the
mutation. The request token governs this wait. An admitted replacement uses
`StartGraphGeneration` with an independent lifetime. A lost HTTP request
cannot stop it. Return its turn ID only after `ExecutionRun.RequireAdmissionAsync`.

`SqliteConversationStore.ReplaceOutputGraph` checks the exact prior row,
run, parent and selections in its transaction. `DeleteCompact` verifies the
exact row and idle graph before rewiring descendants and selections in one
transaction. The command layer never writes SQL or settles a run.

## Verification

Run `dotnet test Agora.Runtime.Tests -c Release --no-restore --filter "FullyQualifiedName~Compact|FullyQualifiedName~Filo|FullyQualifiedName~ChatMessageProjection"`.
Cover stale revisions, revoked access, cancellation around mailbox admission,
queued guidance, successful and failed summaries, and descendant preservation.
These checks use private databases and controlled providers.
