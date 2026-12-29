namespace Agora.Execution;

public interface IProxySettings
{
    DesktopProxySettings ReadProxySettings();
    void ConfigureProxy(DesktopProxySettings proxy);
    string ReadProxyPassword(DesktopProxySettings proxy);
    void SaveProxyPassword(DesktopProxySettings proxy, string password);
}

public sealed partial class DesktopRuntime : IProxySettings { }
