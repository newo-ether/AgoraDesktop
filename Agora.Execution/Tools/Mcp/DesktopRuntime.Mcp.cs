namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public McpServerCatalog McpServers { get; }
    public IReadOnlyList<McpServerConfiguration> McpConfigurations => McpServers.Configurations;
    public bool McpToolsEnabled => McpServers.Enabled;
    public Task SetMcpToolsEnabledAsync(bool enabled) => McpServers.SetEnabledAsync(enabled);
    public Task SaveMcpAsync(McpServerConfiguration configuration, CancellationToken token = default) =>
        McpServers.SaveAsync(configuration, token);
    public Task RemoveMcpAsync(string id, CancellationToken token = default) => McpServers.RemoveAsync(id, token);
    public Task RefreshMcpServerAsync(string id, CancellationToken token = default) => McpServers.RefreshAsync(id, token);
    public Task RefreshMcpAsync(CancellationToken token = default) => McpServers.RefreshAllAsync(token);
}
