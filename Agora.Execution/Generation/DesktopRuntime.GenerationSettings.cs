using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    public void ConfigureGenerationDefault(string field, double? value)
    {
        if (!GenerationParameters.Fields.Contains(field, StringComparer.Ordinal) || field == "contextWindow")
            throw new ArgumentException("Unknown default generation parameter.", nameof(field));
        var parameter = new JsonObject { [field] = value };
        GenerationParameters.Read(JsonSerializer.SerializeToElement(parameter));
        Settings.Update(settings => settings["default" + char.ToUpperInvariant(field[0]) + field[1..]] =
            value is null ? null : field == "maxTokens" ? JsonValue.Create(checked((int)value.Value)) : JsonValue.Create(value.Value));
    }
}
