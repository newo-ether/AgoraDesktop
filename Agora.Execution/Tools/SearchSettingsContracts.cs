namespace Agora.Execution;

public interface IWebSearchSettings
{
    string WebSearchProvider { get; }
    ICredentialEdit? OpenWebKey(string provider);
}

public sealed partial class DesktopRuntime : IWebSearchSettings { }
