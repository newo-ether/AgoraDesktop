# Desktop provider boundaries

## Behavior to preserve

A request uses the admitted model and permissions, the selected durable branch
and the current late-bound prompt. The retained-message view must apply the same
budget as dispatch. Preserve ordered messages, tool IDs, signed protocol history,
unavailable media behavior, supplied model options and provider-specific settings.
A retry starts a new wire request in the same pass. Tool execution requires a
completed pass and an authorized batch. Keep Stop, checkpoint, continuation and
acknowledgement barriers in the same order.

## Source owners

- [OpenAiChatConfiguration](../Agora.Execution/Generation/OpenAiChatConfiguration.cs)
  owns request settings, capability queries, Compact projection and copy methods.
  [Generation controls](../Agora.Execution/Generation/GenerationControls.cs) project
  a resolved model capability into the per-request JSON options. They may change
  the outgoing options only. They never mutate the selected model or save settings.
- [OpenAiChatContext](../Agora.Execution/Generation/OpenAiChatContext.cs) compiles
  the branch and projects retained IDs with the same history budget.
  [ProviderContextGraph](../Agora.Execution/Generation/ProviderContextGraph.cs)
  validates ancestry and indexes protocol descendants for this compile only.
  [ProviderHistory](../Agora.Execution/Generation/ProviderHistory.cs) validates
  stored tool rounds and renders inert history and interruptions.
  [ProviderAttachments](../Agora.Execution/Generation/ProviderAttachments.cs)
  resolves managed files, image content and saved descriptions.
- [OpenAiChatGeneration](../Agora.Execution/Generation/OpenAiChatGeneration.cs)
  connects admission to execution. Request compilation, provider passes and tool
  execution have separate methods. Keep the exact current effect identity for each
  operation. The mailbox and storage transaction still own advancement of the pass.
- [OpenAiChatClient](../Agora.Providers/OpenAi/OpenAiChatClient.cs) runs a single
  transport iterator with one decoder per attempt. [Replay](retry-alignment.md)
  and accounting share its logical request boundary.

## Regression checks

Use model controls and thinking fixtures, context budget and retained-ID cases,
signed history, invalid tool pairs, attachments and image transcription, Compact,
provider wire and replay tests, real tool execution and checkpoint cancellation.
Check the declaration inventory after removing hand-written parts. New provider
logic belongs with the responsible policy or wire decoder. Keep these four types
single declarations.
