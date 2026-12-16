namespace Agora.Execution;

public sealed partial class OpenAiChatConfiguration
{
    internal IReadOnlySet<string>? ContextMessageIds { get; private init; }
    internal string? InitialUserPrompt { get; private init; }
    internal bool ToolsDisabled { get; private init; }
    internal Func<string, string>? OutputTextProjection { get; private init; }

    internal OpenAiChatConfiguration ForCompact(IReadOnlySet<string> contextMessageIds, string invocation,
        Func<string, string> outputProjection) => new(Endpoint, Model, BearerToken, Options, systemPrompt, Headers, protocol: Protocol, apiModel: ApiModel)
    {
        ContextMessageIds = new HashSet<string>(contextMessageIds, StringComparer.Ordinal),
        InitialUserPrompt = invocation,
        ToolsDisabled = true,
        OutputTextProjection = outputProjection,
        MediaRoot = MediaRoot
    };
}
