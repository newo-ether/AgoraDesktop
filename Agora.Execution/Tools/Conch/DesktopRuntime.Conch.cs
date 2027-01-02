using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ConchServerConfiguration(string Id, string Name, Uri Endpoint, bool Enabled = false, string Description = "")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Tunnel { get; init; }

    public static ConchServerConfiguration ViaTailcat(string id, string name, string address, bool enabled, string description)
        => new(id, name, Tailcat.Origin(address), enabled, description) { Tunnel = address };
    public override string ToString() => Name;
}
