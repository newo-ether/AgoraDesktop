using System.Text.Json.Nodes;

namespace Agora.Execution;

public sealed record DesktopProviderKeyEntry(string Id, string Name, string Secret)
{
    public override string ToString() => Name;
}
