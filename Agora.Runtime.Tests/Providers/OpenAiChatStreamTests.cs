using System.Text.Json;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class OpenAiChatStreamTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FinishWithoutDoneAndTrailingUsageCompleteOnce(bool done)
    {
        var decoder = new OpenAiChatStream();
        var first = decoder.Accept(Chunk(new { content = "answer", reasoning_content = "thought" }, "stop"));
        Assert.Equal("thought", Assert.Single(first.OfType<ProviderStreamEvent.ThoughtDelta>()).Text);
        Assert.Equal("answer", Assert.Single(first.OfType<ProviderStreamEvent.TextDelta>()).Text);
        Assert.Empty(first.OfType<ProviderStreamEvent.Completed>());
        Assert.True(decoder.HasSemanticTerminal);
        var usage = decoder.Accept("{\"choices\":[],\"usage\":{\"prompt_tokens\":3,\"opaque\":{\"x\":9}}}");
        Assert.Equal(9, Assert.Single(usage.OfType<ProviderStreamEvent.Usage>()).Data.GetProperty("opaque").GetProperty("x").GetInt32());
        var terminal = done ? decoder.Accept("[DONE]") : decoder.Complete();
        Assert.Single(terminal.OfType<ProviderStreamEvent.Completed>());
        Assert.Empty(decoder.Complete());
        Assert.Empty(decoder.Accept("invalid"));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("tool_calls")]
    [InlineData(null)]
    public void DelayedIdentityKeepsCreationKeyAndOpaqueMetadata(string? reason)
    {
        var decoder = new OpenAiChatStream();
        var first = decoder.Accept(Tools(new { index = 2, opaque = new { signature = "signed" },
            function = new { name = "lookup", arguments = "{\"q\":" } }));
        var initial = Assert.Single(first.OfType<ProviderStreamEvent.ToolCallUpdate>()).Call;
        Assert.Null(initial.Id);
        var last = decoder.Accept(Tools(new { index = 2, id = "call_2", function = new { name = " ", arguments = "1}" } }, reason));
        var update = Assert.Single(last.OfType<ProviderStreamEvent.ToolCallUpdate>()).Call;
        Assert.Equal(initial.StreamKey, update.StreamKey);
        Assert.Equal("lookup", update.Name);
        Assert.Equal("{\"q\":1}", update.Arguments);
        Assert.Equal("signed", update.Metadata.GetProperty("opaque").GetProperty("signature").GetString());
        var terminal = reason is null ? decoder.Accept("[DONE]") : decoder.Complete();
        var call = Assert.Single(Assert.Single(terminal.OfType<ProviderStreamEvent.ToolCallsReady>()).Calls);
        Assert.Equal("call_2", call.Id);
        Assert.Equal(initial.StreamKey, call.StreamKey);
        Assert.Single(terminal.OfType<ProviderStreamEvent.Completed>());
        Assert.Equal("{\"q\":", initial.Arguments);
    }

    [Fact]
    public void GrowingRepeatedArgumentsAndEmptyDeltasAreSnapshotTolerant()
    {
        var decoder = new OpenAiChatStream();
        foreach (var args in new[] { "{\"q\":", "{\"q\":1}", "{\"q\":1}", "" })
            decoder.Accept(Tools(new { index = 0, id = "call", function = new { name = "lookup", arguments = args } }));
        var call = Assert.Single(Assert.Single(decoder.Accept("[DONE]").OfType<ProviderStreamEvent.ToolCallsReady>()).Calls);
        Assert.Equal("{\"q\":1}", call.Arguments);
    }

    [Theory]
    [InlineData("bad name", "{}", "valid")]
    [InlineData("lookup", "{", "valid")]
    [InlineData("lookup", "[]", "valid")]
    [InlineData("lookup", "{}", "bad id")]
    public void MalformedCallsBecomeNonexecutingPairableDiagnostics(string name, string arguments, string id)
    {
        var decoder = new OpenAiChatStream();
        decoder.Accept(Tools(new { index = 0, id, function = new { name, arguments } }, "tool_calls"));
        var terminal = decoder.Complete();
        var call = Assert.Single(Assert.Single(terminal.OfType<ProviderStreamEvent.ToolCallsReady>()).Calls);
        Assert.Equal("agora_malformed_tool_call", call.Name);
        Assert.StartsWith("call_malformed_", call.Id);
        using var diagnostic = JsonDocument.Parse(call.Arguments);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.RootElement.GetProperty("error").GetString()));
        Assert.Single(terminal.OfType<ProviderStreamEvent.Completed>());
    }

    [Fact]
    public void DuplicateIdsCannotAuthorizeTwoOriginalCalls()
    {
        var decoder = new OpenAiChatStream();
        decoder.Accept(Chunk(new { tool_calls = new[] {
            new { index = 0, id = "same", function = new { name = "one", arguments = "{}" } },
            new { index = 1, id = "same", function = new { name = "two", arguments = "{}" } } } }, "tool_calls"));
        var batch = Assert.Single(decoder.Complete().OfType<ProviderStreamEvent.ToolCallsReady>()).Calls;
        Assert.Equal(2, batch.Length);
        Assert.Equal("one", batch[0].Name);
        Assert.Equal("agora_malformed_tool_call", batch[1].Name);
        Assert.NotEqual(batch[0].Id, batch[1].Id);
    }

    [Fact]
    public void EofCannotPromotePartialToolOrPartialText()
    {
        foreach (var chunk in new[] { Chunk(new { content = "partial" }),
            Tools(new { index = 0, id = "call", function = new { name = "lookup", arguments = "{}" } }) })
        {
            var decoder = new OpenAiChatStream();
            decoder.Accept(chunk);
            var terminal = decoder.Complete();
            Assert.Single(terminal.OfType<ProviderStreamEvent.Failed>());
            Assert.Empty(terminal.OfType<ProviderStreamEvent.ToolCallsReady>());
            Assert.Empty(decoder.Complete());
        }
    }

    [Theory]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("max_output_tokens")]
    public void TokenCapDoesNotAuthorizeToolExecution(string reason)
    {
        var decoder = new OpenAiChatStream();
        decoder.Accept(Tools(new { index = 0, id = "call", function = new { name = "lookup", arguments = "{}" } }, reason));
        Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(decoder.Complete()));
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("[]")]
    [InlineData("{\"choices\":[{},{}]}")]
    [InlineData("{\"choices\":[{\"index\":1}]}")]
    [InlineData("{\"choices\":[{\"delta\":{\"content\":42}}]}")]
    public void MalformedOrMultipleChoiceStreamsFailOnce(string wire)
    {
        var decoder = new OpenAiChatStream();
        decoder.Accept(Chunk(new { content = "already visible" }));
        var error = Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(decoder.Accept(wire)));
        Assert.Equal(ProviderFailureKind.Protocol, error.Failure.Kind);
        Assert.Empty(decoder.Accept("[DONE]"));
        Assert.Empty(decoder.Complete());
    }

    [Theory]
    [InlineData("{\"error\":{\"message\":\"quota\"}}", "quota")]
    [InlineData("{\"outcome\":\"failed_to_generate\"}", "failed_to_generate")]
    public void InStreamApiErrorIsNotSuccess(string wire, string expected)
    {
        var decoder = new OpenAiChatStream();
        var failure = Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(decoder.Accept(wire))).Failure;
        Assert.Equal(ProviderFailureKind.Api, failure.Kind);
        Assert.Equal(expected, failure.Message);
        Assert.Empty(decoder.Complete());
    }

    [Fact]
    public void StructuredReasoningFallbackAndTextMarkupStayProtocolLocal()
    {
        var decoder = new OpenAiChatStream();
        var result = decoder.Accept(Chunk(new { content = "<tool_call>{raw}</tool_call>", reasoning = "fallback",
            reasoning_details = new[] { new { type = "reasoning.text", text = " " } } }, "stop"));
        Assert.Equal("fallback", Assert.Single(result.OfType<ProviderStreamEvent.ThoughtDelta>()).Text);
        Assert.Equal("<tool_call>{raw}</tool_call>", Assert.Single(result.OfType<ProviderStreamEvent.TextDelta>()).Text);
        Assert.Empty(decoder.Complete().OfType<ProviderStreamEvent.ToolCallsReady>());
        decoder = new();
        result = decoder.Accept(Chunk(new { reasoning = "duplicate", reasoning_details = new[] {
            new { type = "reasoning.text", text = "structured" } } }, "stop"));
        Assert.Equal("structured", Assert.Single(result.OfType<ProviderStreamEvent.ThoughtDelta>()).Text);
    }

    [Fact]
    public void EmptyTerminalAndIdentityChangesFailClosed()
    {
        Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(new OpenAiChatStream().Accept("[DONE]")));
        var decoder = new OpenAiChatStream();
        decoder.Accept(Tools(new { index = 0, id = "one", function = new { name = "lookup", arguments = "{}" } }));
        Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(decoder.Accept(Tools(new { index = 0, id = "other" }))));
        decoder = new();
        decoder.Accept(Chunk(new { content = "done" }, "stop"));
        Assert.IsType<ProviderStreamEvent.Failed>(Assert.Single(decoder.Accept(Chunk(new { content = "late" }))));
    }

    private static string Chunk(object delta, string? finish = null) => JsonSerializer.Serialize(new {
        choices = new[] { new { index = 0, delta, finish_reason = finish } } });
    private static string Tools(object tool, string? finish = null) => Chunk(new { tool_calls = new[] { tool } }, finish);
}
