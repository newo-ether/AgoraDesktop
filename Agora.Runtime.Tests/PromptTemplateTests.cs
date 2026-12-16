using System.Globalization;
using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class PromptTemplateTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 17, 12, 34, 56, TimeSpan.Zero);
    private static CompiledPrompt Compile(string json) => PromptTemplate.Compile(JsonDocument.Parse(json).RootElement,
        PromptTemplate.Values(Now, "Provider:current", "memory {current_model_id}", "skill catalog"));
    private static StoredMessage Message(string id, StoredMessageRole role, string? model = "Provider:historical") =>
        new(id, "c", null, "r", 0, role, StoredMessageStatus.Success, Now.AddDays(-2).ToUnixTimeMilliseconds(), model);

    [Fact]
    public void OrderedItemsDoNotExpandCustomTextOrInsertedVariableValues()
    {
        var compiled = Compile("""
            {"content":"ignored", "systemItems":[
              {"type":"CUSTOM","value":"literal {date}:"},
              {"type":"PREDEFINED","value":"active_memory"},
              {"type":"CUSTOM","value":"|"},
              {"type":"PREDEFINED","value":"current_model_id"},
              {"type":"PREDEFINED","value":"unknown"}]}
            """);
        Assert.Equal("literal {date}:memory {current_model_id}|current{unknown}", compiled.System);
    }

    [Theory]
    [InlineData("", "", "message")]
    [InlineData("prefix", "suffix", "prefixmessagesuffix")]
    public void LegacyUserWrappersRemainCompatibleAndMissingPromptIsAppended(string before, string after, string expected)
    {
        var legacy = Compile(JsonSerializer.Serialize(new { content = "legacy {current_model_id}",
            userPrependItems = new[] { new { type = "CUSTOM", value = before } },
            userPostpendItems = new[] { new { type = "CUSTOM", value = after } } }));
        Assert.Equal("legacy {current_model_id}", legacy.System);
        Assert.Equal(expected, legacy.Project(Message("u", StoredMessageRole.User), "message"));
        var missing = Compile("""{"userItems":[{"type":"CUSTOM","value":"prefix"}]}""");
        Assert.Equal("prefixmessage", missing.Project(Message("u", StoredMessageRole.User), "message"));
    }

    [Fact]
    public void FirstPromptWinsAndStructuredUserItemsOverrideLegacyWrappers()
    {
        var compiled = Compile("""
            {"userItems":[{"type":"CUSTOM","value":"A"},{"type":"PREDEFINED","value":"prompt"},
              {"type":"CUSTOM","value":"B"},{"type":"PREDEFINED","value":"prompt"},{"type":"CUSTOM","value":"C"}],
              "userPrependItems":[{"type":"CUSTOM","value":"ignored"}]}
            """);
        Assert.Equal("AmessageBC", compiled.Project(Message("u", StoredMessageRole.User), "message"));
        Assert.Equal("message", compiled.Project(Message("a", StoredMessageRole.Model), "message"));
    }

    [Fact]
    public void WrappersUseEachDurableMessageTimestampAndModelWhileSystemUsesRequestValues()
    {
        var compiled = Compile("""
            {"systemItems":[{"type":"PREDEFINED","value":"sent_date"},{"type":"PREDEFINED","value":"message_model_id"}],
             "assistantItems":[{"type":"PREDEFINED","value":"sent_date"},{"type":"CUSTOM","value":"|"},
              {"type":"PREDEFINED","value":"sent_time"},{"type":"CUSTOM","value":"|"},
              {"type":"PREDEFINED","value":"message_model_id"},{"type":"PREDEFINED","value":"prompt"},
              {"type":"PREDEFINED","value":"current_model_id"}]}
            """);
        Assert.Equal(Now.LocalDateTime.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture), compiled.System);
        var message = Message("a", StoredMessageRole.Model);
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(message.Timestamp).LocalDateTime;
        Assert.Equal(timestamp.ToString("yyyy-MM-dd ddd|HH:mm:ss|", CultureInfo.InvariantCulture) + "historicalbodycurrent",
            compiled.Project(message, "body"));
        Assert.DoesNotContain("historical", compiled.Project(Message("other", StoredMessageRole.Model, null), "body"));
    }

    [Theory]
    [InlineData("tool_x")]
    [InlineData("result_x")]
    [InlineData("compact_x")]
    [InlineData("context_summary_x")]
    [InlineData("api_initial_user_x")]
    [InlineData("api_compact_continuation_x")]
    public void SpecialMessageIdentitiesAndEmptyBodiesAreNotWrapped(string id)
    {
        var compiled = Compile("""{"userItems":[{"type":"CUSTOM","value":"prefix"}]}""");
        Assert.Equal("body", compiled.Project(Message(id, StoredMessageRole.User), "body"));
        Assert.Equal("", compiled.Project(Message("normal", StoredMessageRole.User), ""));
    }

    [Fact]
    public async Task GeminiReplayKeepsSignedPartsAndIncludesOrdinaryAssistantWrappers()
    {
        var endpoint = new Uri("http://127.0.0.1:1/chat");
        var payload = JsonSerializer.Serialize(new { text = "answer", geminiEndpoint = endpoint.AbsoluteUri,
            geminiModel = "model", geminiParts = new object[] { new { text = "private thought", thought = true, thoughtSignature = "opaque" }, new { text = "answer" } } });
        var graph = new DurableGraphSnapshot(new StoredConversation("c", "test", "model", 1, 1), [],
            [new StoredMessage("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload("{\"text\":\"question\"}")),
             new StoredMessage("a", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.Success, 2, payload: new JsonObjectPayload(payload)),
             new StoredMessage("next", "c", "a", "r2", 0, StoredMessageRole.User, StoredMessageStatus.Success, 3, payload: new JsonObjectPayload("{\"text\":\"next\"}"))], [], []);
        var config = new OpenAiChatConfiguration(endpoint, "model", protocol: Agora.Providers.ProviderProtocol.Gemini)
            .WithPromptProjection(_ => ValueTask.FromResult(new CompiledPrompt(null, AssistantBefore: "before", AssistantAfter: "after")));
        var request = await OpenAiChatContext.CompileAsync(graph, "next", config, TestContext.Current.CancellationToken);
        var parts = request.Payload.GetProperty("contents")[1].GetProperty("parts");
        Assert.Equal("before", parts[0].GetProperty("text").GetString());
        Assert.Equal("opaque", parts[1].GetProperty("thoughtSignature").GetString());
        Assert.Equal("answer", parts[2].GetProperty("text").GetString());
        Assert.Equal("after", parts[3].GetProperty("text").GetString());
        Assert.Equal(2, graph.Messages[1].Payload.Element.GetProperty("geminiParts").GetArrayLength());
    }

    [Theory]
    [InlineData("{\"systemItems\":null}")]
    [InlineData("{\"systemItems\":[{\"type\":\"UNKNOWN\",\"value\":\"x\"}]}")]
    [InlineData("{\"userItems\":[{\"type\":\"CUSTOM\",\"value\":2}]}")]
    public void MalformedItemsFailClosed(string json) => Assert.Throws<InvalidDataException>(() => Compile(json));
}
