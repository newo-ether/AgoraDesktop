namespace Agora.Execution;

public interface IProxySettings
{
    DesktopProxySettings ReadProxySettings();
    bool TryConfigureProxy(DesktopProxySettings expected, DesktopProxySettings next);
    ICredentialEdit? OpenProxyPassword(DesktopProxySettings endpoint);
}

public sealed partial class DesktopRuntime : IProxySettings { }
