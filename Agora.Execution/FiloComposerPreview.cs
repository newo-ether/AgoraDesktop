using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

internal sealed record FiloControlChanges(JsonObject Settings, string? SystemPromptId = null);
