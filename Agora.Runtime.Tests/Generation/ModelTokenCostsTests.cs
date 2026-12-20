using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ModelTokenCostsTests
{
    [Theory]
    [InlineData(null, 8, 0)]
    [InlineData(" ", 8, 0)]
    [InlineData("OpenAI:mystery", 8, 0)]
    [InlineData("Local:gpt-4o", 8, 0)]
    [InlineData("private/openai/unknown", 3, 3)]
    [InlineData("openai/deepseek-chat", 8, 0)]
    [InlineData("gateway:openai/GPT-4o", 3, 3)]
    [InlineData("o1", 3, 3)]
    [InlineData("o3-mini", 3, 3)]
    [InlineData("o4.1", 3, 3)]
    [InlineData("chatgpt-latest", 3, 3)]
    [InlineData("hermes-o1-tuned", 8, 0)]
    [InlineData("o13", 8, 0)]
    public void ModelIdentityDrivesFraming(string? id, int perMessage, int overhead)
    {
        var costs = ModelTokenCosts.For(id);
        Assert.Equal(perMessage, costs.PerMessage);
        Assert.Equal(overhead, costs.RequestOverhead);
        Assert.Equal(16, costs.PerToolDefinition);
        Assert.Equal(16, costs.PerToolCall);
        Assert.Equal(0, costs.ToolSetOverhead);
    }

    [Theory]
    [InlineData("claude-opus-5-5-20260401", 286)]
    [InlineData("claude-opus-5-20260101", 286)]
    [InlineData("claude-opus-4-8", 290)]
    [InlineData("claude-opus-4-7", 675)]
    [InlineData("claude-opus-4-6", 497)]
    [InlineData("claude-opus-4-5", 496)]
    [InlineData("anthropic/claude-opus-4-1-20250805", 313)]
    [InlineData("anthropic/opus-4", 313)]
    [InlineData("claude-sonnet-5-20260201", 354)]
    [InlineData("claude-sonnet-4.6", 497)]
    [InlineData("My Gateway:claude-sonnet-4-5", 496)]
    [InlineData("claude-sonnet-4", 313)]
    [InlineData("claude-haiku-4-5", 496)]
    [InlineData("claude-3-5-haiku-20241022", 264)]
    [InlineData("claude-3-7-sonnet-20250219", 675)]
    [InlineData("claude-latest", 675)]
    public void ClaudeToolPreambleUsesComposeTable(string id, int expected)
    {
        var costs = ModelTokenCosts.For(id);
        Assert.Equal(8, costs.PerMessage);
        Assert.Equal(0, costs.RequestOverhead);
        Assert.Equal(expected, costs.ToolSetOverhead);
    }

    // Goldens shared with Agora provider/cloud ImagePixelCostTest.
    [Theory]
    [InlineData("claude-sonnet-4-5", 200, 200, 64)]
    [InlineData("claude-3-7-sonnet-20250219", 1920, 1080, 1560)]
    [InlineData("claude-opus-4-6", 1500, 2000, 1564)]
    [InlineData("anthropic/claude-opus-4-7", 1920, 1080, 2691)]
    [InlineData("claude-opus-5-20260601", 3840, 2160, 4784)]
    [InlineData("claude-latest", 200, 200, 49)]
    [InlineData("openai/gpt-4o", 512, 512, 255)]
    [InlineData("GPT-4O-2024-08-06", 2048, 4096, 1105)]
    [InlineData("gpt-4o-mini", 512, 512, 8500)]
    [InlineData("gpt-4.1", 1024, 1024, 765)]
    [InlineData("openai/gpt-4.1-mini-2025-04-14", 1024, 1024, 1659)]
    [InlineData("gpt-5.1", 1, 1, 210)]
    [InlineData("o1-pro", 1, 1, 225)]
    [InlineData("gpt-5.2", 2048, 1536, 3687)]
    [InlineData("gpt-5.4-nano", 4096, 4096, 3000)]
    [InlineData("gpt-5.5", 4096, 4096, 12000)]
    [InlineData("gpt-5.6-sol", 4096, 4096, 19661)]
    [InlineData("gpt-6-astra", 8192, 8192, 78644)]
    [InlineData("gpt-4o-audio-preview", 1024, 1024, 1024)]
    [InlineData("gpt-5.4-special", 513, 33, 34)]
    [InlineData("models/gemini-2.5-flash", 384, 384, 258)]
    [InlineData("gemini-1.5", 960, 540, 1548)]
    [InlineData("gemini-3-pro", 200, 200, 1120)]
    [InlineData("gemini-4-flash", 4096, 2048, 1120)]
    [InlineData("gemini-future", 200, 200, 49)]
    [InlineData("deepseek-flash", 1, 1, 184)]
    [InlineData("deepseek/deepseek-v4-flash-vision-exp", 1000, 1000, 602)]
    [InlineData("deepseek-flash", 1920, 1080, 968)]
    [InlineData("deepseek-flash", 1080, 1920, 986)]
    [InlineData("deepseek-flash", 5000, 5000, 994)]
    [InlineData("deepseek-flash", 999999, 1, 1024)]
    [InlineData("deepseek-flash", 1, 999999, 1024)]
    [InlineData("deepseek-flash", 4096, 512, 981)]
    [InlineData("deepseek-flash", 1075, 1520, 1001)]
    [InlineData("deepseek-chat", 200, 200, 49)]
    [InlineData("generic", int.MaxValue, int.MaxValue, int.MaxValue)]
    [InlineData("gemini-2", 1, int.MaxValue, int.MaxValue)]
    public void RawImageCostFollowsModelAndArtifact(string model, int width, int height, int expected) =>
        Assert.Equal(expected, ModelTokenCosts.For(model).Image(width, height));

    [Fact]
    public void MissingDimensionsUseOneReservationPerImage()
    {
        foreach (string? name in new[] { null, "gpt-4o", "gemini-3-pro", "claude-opus-4-6", "deepseek-flash" })
        {
            var costs = ModelTokenCosts.For(name);
            Assert.Equal(1024, costs.Image(null, 200));
            Assert.Equal(1024, costs.Image(32, 0));
            Assert.Equal(1024, costs.Image(-1, 32));
            Assert.Equal(1024, costs.Image(null, null));
        }
    }
}
