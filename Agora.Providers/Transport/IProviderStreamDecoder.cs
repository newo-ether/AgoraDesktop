namespace Agora.Providers;

// Owned by a single HTTP attempt. A semantic finish can start the optional usage
// tail, but only the protocol can authorize tools or emit the terminal result.
internal interface IProviderStreamDecoder
{
    bool IsClosed { get; }
    bool HasSemanticTerminal { get; }
    IReadOnlyList<ProviderStreamEvent> Accept(string payload);
    IReadOnlyList<ProviderStreamEvent> Complete();
    IReadOnlyList<ProviderStreamEvent> Fail(ProviderFailure failure);
}
