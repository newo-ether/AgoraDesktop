namespace Agora.Execution;

public interface IWebSearchSettings
{
    bool WebSearchEnabled { get; }
    int WebSearchLimit { get; }
    string WebSearchProvider { get; }
    string WebSearchBaseUrl { get; }
    string ReadWebKey(string provider);
    void SaveWebKey(string provider, string secret);
}

public interface IConversationSearchSettings
{
    bool AccessPastConversations { get; }
    int SearchContextWindow { get; }
    int SearchMatchLimit { get; }
}

public sealed partial class DesktopRuntime : IWebSearchSettings, IConversationSearchSettings { }
