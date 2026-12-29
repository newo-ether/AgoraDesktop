namespace Agora.Execution;

public interface IWebSearchSettings
{
    string WebSearchProvider { get; }
    string ReadWebKey(string provider);
    void SaveWebKey(string provider, string secret);
}

public sealed partial class DesktopRuntime : IWebSearchSettings { }
