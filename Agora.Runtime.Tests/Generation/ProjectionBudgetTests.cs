using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProjectionBudgetTests
{
    [Fact]
    public async Task AssistantOnlyImportedPrefixDoesNotBecomeAnAnchor()
    {
        var config = Configuration("model").WithContextBudget(4096);
        var graph = Graph([Row("answer", null, StoredMessageRole.Model, """{"text":"orphan"}""")]);
        var retained = await OpenAiChatContext.RetainedMessageIdsAsync(graph, "answer", config,
            JsonSerializer.SerializeToElement(Array.Empty<object>()), TestContext.Current.CancellationToken);
        Assert.Empty(retained);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LimitRoundsEachCompleteProtocolUnitWhileTheRingRoundsTheirSum(bool withToolRound)
    {
        var config = Configuration("model");
        var token = TestContext.Current.CancellationToken;
        var history = new List<StoredMessage> { User("u", null) };
        if (withToolRound)
        {
            history.Add(Row("tool_call", "u", StoredMessageRole.Model,
                """{"text":"a b c d e","segments":[{"type":"tool","toolName":"read","toolCallId":"id","toolArgs":"{}"}]}"""));
            history.Add(Row("result_call", "tool_call", StoredMessageRole.User,
                """{"segments":[{"type":"tool","toolName":"read","toolCallId":"id","toolResult":"a b c d e"}]}"""));
        }
        else history.Add(Row("answer", "u", StoredMessageRole.Model, """{"text":"a b c"}"""));
        history.Add(User("next", history[^1].Id));
        var graph = Graph(history);
        var messages = await OpenAiChatContext.CompileMessagesAsync(graph, "next", config, token);
        var estimate = ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new { messages }), null, config.ApiModel);
        Assert.Equal(withToolRound ? 4 : 3, messages.Count);
        int required = estimate.System + ContextTokenEstimate.Margin(estimate.Rows[0]) +
            ContextTokenEstimate.Margin(estimate.Rows[1..^1].Sum()) + ContextTokenEstimate.Margin(estimate.Rows[^1]);
        Assert.True(required > estimate.Total);
        if (withToolRound) Assert.True(required < estimate.System + estimate.Rows.Sum(ContextTokenEstimate.Margin));

        var all = await OpenAiChatContext.CompileAsync(graph, "next", config.WithContextBudget(required), token);
        Assert.Equal(history.Count, all.Payload.GetProperty("messages").GetArrayLength());
        var trimmed = await OpenAiChatContext.CompileAsync(graph, "next", config.WithContextBudget(required - 1), token);
        Assert.Equal(1, trimmed.Payload.GetProperty("messages").GetArrayLength());
        var retained = await OpenAiChatContext.RetainedMessageIdsAsync(graph, "next", config.WithContextBudget(required - 1),
            JsonSerializer.SerializeToElement(Array.Empty<object>()), token);
        Assert.Equal("next", Assert.Single(retained));
    }

    [Fact]
    public async Task ContextUsageReportsEachImageRuleAndDistinguishesMissingFilesFromUnknownDimensions()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        string media = Directory.CreateDirectory(Path.Combine(paths.Root, "media")).FullName;
        string image = Path.Combine(media, "image.png"), broken = Path.Combine(media, "broken.png");
        File.WriteAllBytes(image, Convert.FromBase64String(png));
        File.WriteAllBytes(broken, [1, 2, 3]);
        var payload = JsonSerializer.Serialize(new { images = new[] { image, image, broken, Path.Combine(media, "missing.png") } });
        var graph = Graph([Row("u", null, StoredMessageRole.User, payload)]);
        var token = TestContext.Current.CancellationToken;
        var generic = await runtime.EstimateContextAsync("c", Configuration("model"), token, graph);
        var repeated = await runtime.EstimateContextAsync("c", Configuration("model"), token, graph);
        Assert.Equal(generic, repeated);
        Assert.Equal(generic.GetHashCode(), repeated.GetHashCode());
        Assert.True(generic.HasHeuristicImages);
        Assert.True(generic.HasMissingImageDimensions);
        Assert.True(generic.HasUnavailableImages);
        Assert.Equal(4, generic.ImageEstimates.Count);
        Assert.Equal(new ContextImageEstimate(1, ImageEstimateBasis.Heuristic, "unpublished-32px-patch-proxy", false), generic.ImageEstimates[0]);
        Assert.Equal(generic.ImageEstimates[0], generic.ImageEstimates[1]);
        Assert.Equal(new ContextImageEstimate(1024, ImageEstimateBasis.MissingDimensions, "missing-dimensions-reservation", false), generic.ImageEstimates[2]);
        Assert.Equal(generic.ImageEstimates[2] with { Unavailable = true }, generic.ImageEstimates[3]);
        var documented = await runtime.EstimateContextAsync("c", Configuration("gpt-4o"), token, graph);
        Assert.False(documented.HasHeuristicImages);
        Assert.Equal(new ContextImageEstimate(255, ImageEstimateBasis.Documented, "openai-4o-4.1-auto", false), documented.ImageEstimates[0]);
    }

    private static OpenAiChatConfiguration Configuration(string model) => new(new Uri("http://127.0.0.1:1/chat"), model);
    private static DurableGraphSnapshot Graph(List<StoredMessage> messages) =>
        new(new StoredConversation("c", "test", "model", 1, 1), [], messages, [], []);
    private static StoredMessage User(string id, string? parent) =>
        Row(id, parent, StoredMessageRole.User, """{"text":"a b c"}""");
    private static StoredMessage Row(string id, string? parent, StoredMessageRole role, string json) =>
        new(id, "c", parent, "r", 0, role, StoredMessageStatus.Success, 1, payload: new JsonObjectPayload(json));
}
