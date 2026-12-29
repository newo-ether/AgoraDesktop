namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    internal string? InitialUserPrompt { get; private init; }
    internal bool ToolsDisabled { get; private init; }
    internal CompactPlanProjection? Plan { get; set; }
    internal string? CompactPlanJson { get; set; }
    internal Func<string, bool, string>? OutputTextProjection { get; private init; }

    internal OpenAiChatConfiguration ForCompact(string prompt, bool preserve, Func<string, bool, string> outputProjection) =>
        new(Endpoint, Model, BearerToken, Options, preserve ? systemPrompt : _ => ValueTask.FromResult<string?>(prompt),
            Headers, protocol: Protocol, apiModel: ApiModel)
        {
            CatalogProvider = CatalogProvider, PromptCache = PromptCache,
            AccountTransport = AccountTransport,
            InitialUserPrompt = preserve ? prompt + "\n\n" + CompactDefaults.Control : CompactDefaults.Control,
            ToolsDisabled = true,
            OutputTextProjection = outputProjection,
            MediaRoot = MediaRoot,
            ErrorLanguage = ErrorLanguage,
            PromptProjection = preserve ? PromptProjection : null,
            ReplayReasoning = preserve && ReplayReasoning,
            Plan = preserve ? Plan : null,
            LocalFilesAvailable = preserve ? LocalFilesAvailable : null,
            ImagePolicy = ImagePolicy,
            Transcription = Transcription
        };
}
