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

public interface IShellDevices
{
    IReadOnlyList<ConchServerConfiguration> ConchConfigurations { get; }
    IReadOnlyList<SshServerConfiguration> SshConfigurations { get; }
    string? ConchKeyForEdit(ConchServerConfiguration expected);
    string? SshPasswordForEdit(SshServerConfiguration expected);
    bool HasConchSession(string id);
    bool HasSshSession(string id);
    bool UsesSshPrivateKey(string id);
    void SaveConch(ConchServerConfiguration configuration, string? sessionKey = null, bool replaceProtocol = false);
    void SaveSsh(SshServerConfiguration server, string? password = null, string? privateKey = null,
        string? passphrase = null, bool replaceProtocol = false);
    void RemoveConch(string id);
    void RemoveSsh(string id);
    SettingsDeletion PrepareDeletion(ConchServerConfiguration expected);
    SettingsDeletion PrepareDeletion(SshServerConfiguration expected);
}

public enum ShellPreference { Tools, Confirmation, Local }

public interface IShellSettings : IShellDevices
{
    bool ShellEnabled { get; }
    bool ShellConfirmEnabled { get; }
    bool LocalShellEnabled { get; }
    void SetPreference(ShellPreference preference, bool enabled);
}

public sealed partial class DesktopRuntime : IMcpSettings, IShellSettings
{
    void IShellSettings.SetPreference(ShellPreference preference, bool enabled) =>
        Settings.Update(root => root[preference switch
        {
            ShellPreference.Tools => "shellEnabled",
            ShellPreference.Confirmation => "shellConfirmEnabled",
            ShellPreference.Local => "localShellEnabled",
            _ => throw new ArgumentOutOfRangeException(nameof(preference))
        }] = enabled);
}
