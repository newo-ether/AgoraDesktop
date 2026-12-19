namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    internal string? InitialUserPrompt { get; private init; }
    internal bool ToolsDisabled { get; private init; }
    internal CompactPlanProjection? Plan { get; set; }
    internal string? CompactPlanJson { get; set; }
    internal Func<string, string>? OutputTextProjection { get; private init; }

    internal OpenAiChatConfiguration ForCompact(string invocation,
        Func<string, string> outputProjection) => new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
    {
        CatalogProvider = CatalogProvider,
        AccountTransport = AccountTransport,
        InitialUserPrompt = invocation,
        ToolsDisabled = true,
        OutputTextProjection = outputProjection,
        MediaRoot = MediaRoot
    };
}
