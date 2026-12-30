# Provider replay after partial output

## Product behavior

Android is the reference for the [stream interruption scenario](agent-loop-parity.md).
Desktop previously suppressed all retries once text, reasoning or a tool event
appeared. A selected transient failure now consumes the same retry budget before
or after output. Keep one Run, one pass and one final outcome. Show retry progress
with the last failure available on Stop. New output clears that diagnostic.
The final exhausted attempt keeps its own partial answer and one terminal error.
An actual token limit or permanent rejection remains terminal.

## Interface and integration

1. [The transport](../Agora.Providers/OpenAi/OpenAiChatClient.Retry.cs) owns one
   attempt iterator per request. Retain the account-specific rate limit switch
   and the one-shot 401 refresh. Emit one typed `Retrying` carrying the actual
   failure after disposing the failed attempt and before the cancellable wait.
   The next request recompiles the same pass with a fresh decoder.
2. [The generation worker](../Agora.Execution/Generation/OpenAiChatWorker.cs)
   restores the accumulator to its pre-request state. Discard speculative text,
   thoughts, timing, token usage, citations, protocol items, local tool calls,
   hosted tools and metadata. Preserve prior committed tool segments, usage,
   thought time and completed image transcriptions. Only a successfully completed
   pass may hand a ready tool batch to execution.
3. Send the restored snapshot through the existing ordered display and durable
   checkpoint paths before waiting. [The merge](../Agora.Storage/CheckpointPayloadMerge.cs)
   clears obsolete optional attempt fields for retry snapshots and preserves
   unrelated fields. A lost checkpoint owner, Stop or cancelled delay ends the
   operation without starting another attempt. Stop retains the error segment
   in the regular stopped message. No new storage schema or background worker.

## Verification

Compare Android `ProviderPassRetryAccumulatorTest` and
`GenerationRetryErrorPersistenceTest` with Desktop `ProviderRetryTests`,
`ProviderBodyRetryTests` and `ProviderReplayTests`. Include a read failure after
an accepted tool round, a partial unaccepted tool call, payload reset before
backoff, cancellation, exhaustion, successful replacement and permanent failures.
Use isolated stores, loopback streams and injected delays.
