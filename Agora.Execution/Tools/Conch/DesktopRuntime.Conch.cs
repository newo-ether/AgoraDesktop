using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed record ConchServerConfiguration(string Id, string Name, Uri Endpoint, bool Enabled = false, string Description = "");
