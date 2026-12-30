# Desktop queue admission

## Required behavior

The Android queued drain is the reference. Each accepted Send keeps its queue ID,
separate bubble, payload, media indices, provenance and acknowledgement, even for
two identical plain messages. At the next legal boundary the retained FIFO forms
one parent chain in one fresh Run. The model answers the whole chain once.
A tool continuation with no input still creates no user row. Old merged history
is left intact. Queue entries remain in memory until graph admission.

The last retained Send selects the request, model and worker. A later change to
the chat selector cannot redirect it. Removing that Send before claim exposes
the preceding selection. Revalidate the exact provider, endpoint and model,
resolve live credentials and apply current restrictions at execution. Carry
forward session group denials across retained inputs. No stale model fallback.
A failed preparation or admission leaves messages available for explicit retry.
Stop and completion apply the same drain rule after settlement. Rejected or
failed Compact cannot consume a pending queue.

## Ownership and interfaces

- [DesktopRuntime](../Agora.Execution/DesktopRuntime.cs) captures the submitted
  model selection. Both manual input and subagent delivery use the same selection
  validation. The branch and membership are read at admission.
- [ConversationRuntime](../Agora.Execution/Conversations/ConversationRuntime.Queue.cs)
  serializes enqueue, withdrawal, receipt retirement, preparation and claim.
  Ignore the result of an asynchronous preparation if its selected item changed.
  Keep Remote previews tied to the proposed Run until it is durable. Only
  unclaimed eligible manual entries allow Remote removal.
- [Admission](../Agora.Execution/Conversations/ConversationRuntime.Admission.cs)
  commits the retained inputs, model placeholder, Run and selections together.
  On failure restore the exact IDs ahead of later arrivals. Reconcile uncertain
  persistence by Run ID before deciding to restore. No tool or provider starts
  from an unbound claim.

## Verification

Exercise completion and Stop, duplicate input, attachment-only input, manual
and automatic sources, withdrawn selections, delayed preparation, credential
or model changes, failed admission, and terminal handoff. Check persisted rows,
their parent chain and proposal IDs, request model and provider body. Use
GuidanceQueueTests, ImageGuidanceTests, WebChatParityTests, FiloQueueTests,
ToolBoundaryTests and the subagent suites. Compare with the Android
QueuedGuidanceDrainExecutorTest and the [loop matrix](agent-loop-parity.md).
