using System.Text.Json;

namespace Agora.Execution;

// A snapshot of the segment's display state. The provider's original wire payload stays unchanged.
public static partial class ToolLabels
{
    public sealed record Presentation
    {
        public required string Kind { get; init; }
        public required string Name { get; init; }
        public required string State { get; init; }
        public string? ErrorMessage { get; init; }
        public string? Device { get; init; }
        public string? Subject { get; init; }
        public string? RawArguments { get; init; }
        public string? RawResult { get; init; }
        public string? RawTextResult { get; init; }
        public string? RawStructuredResult { get; init; }
        public string? LiveOutput { get; init; }
        public string? Provider { get; init; }
        public JsonElement Arguments { get; init; }
        public JsonElement Result { get; init; }
        public int? ExitCode { get; init; }
        public int? Count { get; init; }
        public string? JobId { get; init; }
        public string? JobState { get; init; }
        public string? Destination { get; init; }
        public string? Operation { get; init; }
        public string? Outcome { get; init; }
        public long? TransferBytes { get; init; }
        public int? AnsweredCount { get; init; }
        public bool IsActive => State is "CALLING" or "RUNNING";
    }
}
