using System.Collections.Immutable;
using System.Text.Json;

namespace Agora.Providers;

public enum ProviderFailureKind { Api, Network, Protocol }

public sealed record ProviderFailure(ProviderFailureKind Kind, string Message, int? HttpStatus = null,
    bool RetryableTransport = false)
{
    internal TimeSpan? RetryAfter { get; init; }
    internal bool Permanent { get; init; }
}

public sealed record ProviderToolCall
{
    public string StreamKey { get; }
    public string? Id { get; }
    public string Name { get; }
    public string Arguments { get; }
    public JsonElement Metadata { get; }

    public ProviderToolCall(string streamKey, string? id, string name, string arguments, JsonElement metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamKey);
        StreamKey = streamKey;
        Id = id;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
        Metadata = metadata.Clone();
    }
}

public abstract record ProviderStreamEvent
{
    private ProviderStreamEvent() { }
    public sealed record TextDelta(string Text) : ProviderStreamEvent;
    public sealed record ThoughtDelta(string Text) : ProviderStreamEvent;
    public sealed record ToolCallUpdate(ProviderToolCall Call) : ProviderStreamEvent;
    public sealed record ToolCallsReady(ImmutableArray<ProviderToolCall> Calls) : ProviderStreamEvent;
    public sealed record Retrying(int Attempt, int Maximum, TimeSpan Delay) : ProviderStreamEvent
    {
        public ProviderFailure? Failure { get; init; }
    }
    public sealed record Completed(string FinishReason) : ProviderStreamEvent;
    public sealed record Failed(ProviderFailure Failure) : ProviderStreamEvent;

    public sealed record ProtocolItem : ProviderStreamEvent
    {
        public JsonElement Data { get; }
        public ProtocolItem(JsonElement data) => Data = data.Clone();
    }
    public sealed record HostedTool : ProviderStreamEvent
    {
        public JsonElement Data { get; }
        public HostedTool(JsonElement data) => Data = data.Clone();
    }

    public sealed record Usage : ProviderStreamEvent
    {
        public JsonElement Data { get; }
        public Usage(JsonElement data) => Data = data.Clone();
    }

    // Preserve opaque protocol fields without making them executable runtime state.
    public sealed record Metadata : ProviderStreamEvent
    {
        public JsonElement Data { get; }
        public Metadata(JsonElement data) => Data = data.Clone();
    }
}
