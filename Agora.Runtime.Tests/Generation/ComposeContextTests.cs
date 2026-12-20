using System.Text.Json;
using Agora.Execution;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ComposeContextTests
{
    [Theory]
    [InlineData("现在我们来测试一下这段对话的上下文估算。", 1500)]
    [InlineData("The quick brown fox jumps over the lazy dog. ", 1001)]
    [InlineData("{\"query\":\"今天的天气怎么样？\",\"num_results\":3}", 1400)]
    [InlineData("let value = items.filter(x => x.id !== null).length;\n", 1400)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", 2000)]
    public void UsesAndroidVocabularyOnLongSamples(string sample, int expected) =>
        Assert.Equal(expected, ContextTokenEstimate.CountText(string.Concat(Enumerable.Repeat(sample, 100))));

    [Fact]
    public void ALongRepeatedRunFitsTheWindowAndTheOversizedFixtureStillExceedsIt()
    {
        int Estimate(int length) => ContextTokenEstimate.CountRequest(JsonSerializer.SerializeToElement(new
        {
            messages = new[] { new { role = "user", content = new string('x', length) } }
        }));
        Assert.Equal(2500, ContextTokenEstimate.CountText(new string('x', 20_000)));
        Assert.True(Estimate(20_000) < 4096);
        Assert.True(Estimate(40_000) > 4096);
    }

    [Fact]
    public void ToolRoundPricesOnlyNormalizedFieldsAndOneVisibleResult()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            messages = new object[]
            {
                new { role = "system", content = "system" },
                new { role = "user", content = "question" },
                new { role = "assistant", content = "", tool_calls = new[] { new { id = "call", type = "function",
                    function = new { name = "web_search", arguments = "{\"query\":\"今天的天气怎么样？\",\"num_results\":3}" } } } },
                new { role = "tool", tool_call_id = "call", content = "今天没有下雨。" },
                new { role = "assistant", content = "answer", reasoning_content = "思考内容" }
            }
        });
        // Token counts from Android BpeTextTokenCounter. OpenAI framing is 3 per message and 3 per request.
        var usage = ContextTokenEstimate.Measure(payload, null, "gpt-4o");
        Assert.Equal(new long[] { 0, 4, 3+16+2+14, 3+16+2+14+5, 3+1+3 }, usage.Rows);
        Assert.Equal(8, usage.System);
        Assert.Equal(0, usage.Tools);
        Assert.Equal(95, usage.Messages);
        Assert.Equal(103, usage.Total);
    }

    [Fact]
    public void ImageHeaderAndPreviewUseTheSameDimensionsRegardlessOfEncodedLength()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
        int Count(string url) => ContextTokenEstimate.Measure(JsonSerializer.SerializeToElement(new
        {
            messages = new[] { new { role = "user", content = new[] { new { type = "image_url", image_url = new { url } } } } }
        }), null, "generic").Messages;
        string file = Path.GetTempFileName();
        try
        {
            var data = Convert.FromBase64String(png).Concat(new byte[160_000]).ToArray();
            File.WriteAllBytes(file, data);
            Assert.Equal(10, Count(ImageTokenEstimate.Preview(file)));
            Assert.Equal(10, Count("data:image/png;base64," + Convert.ToBase64String(data)));
            Assert.Equal(1136, Count("agora-image-estimate"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task EstimateReadsOnlyPreviouslyCompletedImageDescriptions()
    {
        var config = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1/"), "model");
        config.Transcription = _ => throw new InvalidOperationException("An estimate must never invoke transcription");
        var graph = new DurableGraphSnapshot(new StoredConversation("c", "test", "model", 1, 1), [],
        [
            new StoredMessage("u", "c", null, "r", 0, StoredMessageRole.User, StoredMessageStatus.Success, 1,
                payload: new JsonObjectPayload("""{"text":"question","images":["a","b","c"]}""")),
            new StoredMessage("a", "c", "u", "r", 1, StoredMessageRole.Model, StoredMessageStatus.Success, 2,
                payload: new JsonObjectPayload("""{"text":"answer","segments":[{"type":"transcription","transcribed":true,"sourceId":"u","imageIndex":0,"imageCount":2,"content":"description"}]}"""))
        ], [], []);
        var projected = await OpenAiChatContext.CompileMessagesAsync(graph, "a", config, TestContext.Current.CancellationToken, accountPendingTools:true);
        var parts = projected[0]!["content"]!.AsArray();
        Assert.Equal(3, parts.Count);
        Assert.Contains("description", parts[1]!["text"]!.GetValue<string>());
        Assert.Equal("image_url", parts[2]!["type"]!.GetValue<string>());
    }
}
