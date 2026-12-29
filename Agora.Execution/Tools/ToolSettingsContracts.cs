namespace Agora.Execution;

public interface IMcpSettings
{
    bool McpToolsEnabled { get; }
    IReadOnlyList<McpServerConfiguration> McpConfigurations { get; }
    Task SetMcpToolsEnabledAsync(bool enabled);
    Task SaveMcpAsync(McpServerConfiguration configuration, CancellationToken token = default);
    Task RemoveMcpAsync(string id, CancellationToken token = default);
    SettingsDeletion PrepareDeletion(McpServerConfiguration expected);
    Task RefreshMcpServerAsync(string id, CancellationToken token = default);
    Task RefreshMcpAsync(CancellationToken token = default);
}

public interface IMcpStatus
{
    event Action? Changed;
    IReadOnlyList<McpServerSnapshot> Snapshots { get; }
    IReadOnlyList<McpRemoteTool> RemoteTools(string serverId);
}

public sealed partial class McpRegistry : IMcpStatus { }

public sealed partial class DesktopRuntime : IMcpSettings { }
