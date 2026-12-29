namespace Agora.Execution;

public interface IMcpStatus
{
    event Action? Changed;
    IReadOnlyList<McpServerSnapshot> Snapshots { get; }
    IReadOnlyList<McpRemoteTool> RemoteTools(string serverId);
}

public sealed partial class McpRegistry : IMcpStatus { }
