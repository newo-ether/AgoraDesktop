# Conversation execution ownership

## External behavior and compatibility

Maintain Android parity for direct and queued sends, duplicate manual input,
operator Stop, synchronous tool handoff, agent receipts and automatic Compact.
Keep the [queue contract](queue-alignment.md), [loop comparison](agent-loop-parity.md)
and [recovery contract](open-recovery.md). No model, payload, graph, settings,
protocol, provider or visible notification change. Existing method signatures,
events and fault injection points are the compatibility boundary.

## Ownership and integration

One RuntimeHost owns the registry. Each conversation has one bounded mailbox,
one reducer state and at most one accepted run. The caller owns the SQLite
store. Do not give a collaborator the whole ConversationRuntime or introduce
another partial. Choose the operation owner before adding a command.

| Owner | Contract |
| --- | --- |
| [ConversationRuntime](../Agora.Execution/Conversations/ConversationRuntime.cs) | Public operations, direct admission, agent capacity, graph maintenance and terminal handoff. The queue starts a prepared batch using the same admission path as direct input. |
| [GuidanceQueue](../Agora.Execution/Conversations/GuidanceQueue.cs) | Single writer for pending items, protected preparation, automatic follow-ups, media claims and queue notifications. Mutate the queue inside a mailbox submission. Recheck the exact retained preparation after awaiting work. A narrow synchronous callback starts an accepted batch before unclaiming the FIFO prefix. |
| [ConversationMailbox](../Agora.Execution/Conversations/ConversationMailbox.cs) | One reader, capacity 64, waiting writers, asynchronous replies and the accepted task set. External calls check closure and maintenance both before enqueue and on execution. Owned settlements may finish while closing. |
| [RunOwnership](../Agora.Execution/Conversations/RunOwnership.cs) | Sole reducer state writer, monotonically increasing claim token and accepted work reference. Release only the exact work. A display read is observational and never authorizes execution. |
| [RunAdmission and AcceptedRun](../Agora.Execution/Conversations/ConversationRuntime.Admission.cs) | Prepare the proposed identities and durable input. Reconcile every uncertain commit by the exact Run ID. Only an absent Run permits restoration of the original input IDs ahead of later arrivals. |
| [RunExecution](../Agora.Execution/Conversations/ConversationRuntime.Execution.cs) | After reducer binding, run the worker or schedule Stop. Serialize checkpoints, commit tool results and bind the next pass in the same mailbox action. Maintain one terminal write and both execution and persistence barriers. |
| [Guidance](../Agora.Execution/Conversations/ConversationRuntime.Queue.cs) | Pure batch, permission, proposal and receipt rules. Repeated text represents independent sends. The last retained send owns configuration. |

## Invariants at suspension points

1. Prepare off the mailbox. Recheck the pending item before claiming a FIFO
   batch. Admission through a remote connection stops observing its cancellation
   once the desktop owns the request. A claim cancelled after reduction is
   abandoned using that exact identity.
2. A Stop for an older run leaves the current queue and pending follow-up
   unchanged. A Stop during admission binds the committed identity before
   finalizing. Cancellation callbacks may outlive the worker. Preserve the
   cancellation wait before reporting coroutine settlement.
3. An ordinary checkpoint waits for its predecessor to settle. Its failure
   belongs to its original caller. Tool advancement must observe predecessor
   failure and revalidate the committing pass after that wait. A successful
   pass write, agent acknowledgement and reducer bind cannot interleave with
   Stop. Do not replay a tool to repair an uncertain completion.
4. Closing rejects external work while permitting owned callbacks. Capture
   accepted tasks inside the mailbox, await settlement, dispose cancellation
   resources and complete the channel. A non-durable terminal result requires
   explicit recovery on reopen. Do not clear a newer owner on a late callback.

## Verification

Exercise mailbox saturation, cancellation before and after claim, both sides
of the admission commit, uncertain persistence, competing Stop and completion,
failed and delayed checkpoints, single tool execution, agent capacity, graph
maintenance, FIFO restoration, queue removal and remote receipt visibility.
Use isolated conversation, guidance, automation, agent, Filo and protocol tests.
Compare public declarations and decision order before and after extraction.
The collaborating owners move together on rollback. The database needs no migration.
