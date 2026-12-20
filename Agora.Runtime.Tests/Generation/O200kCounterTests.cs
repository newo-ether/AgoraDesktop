using System.IO.Compression;
using System.Security.Cryptography;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class O200kCounterTests
{
    // All Android tokenizers/o200k_ref.json fixtures produced with tiktoken 0.12.0.
    [Theory]
    [InlineData("", 0)]
    [InlineData("The quick brown fox jumps over the lazy dog.", 10)]
    [InlineData("Hello, world!", 4)]
    [InlineData("\u4eca\u5929\u5929\u6c14\u5f88\u597d\uff0c\u6211\u60f3\u51fa\u95e8\u8dd1\u6b65\u3002", 11)]
    [InlineData("Agora \u662f\u4e00\u4e2a Android \u4e0a\u7684\u672c\u5730 AI \u5ba2\u6237\u7aef\u3002", 13)]
    [InlineData("\ud83d\ude80 ship it \ud83d\udd25\ud83d\udd25", 7)]
    [InlineData("fun main() {\n    println(\"hi\")\n}\n", 10)]
    [InlineData("{\"role\": \"user\", \"content\": [{\"type\": \"text\", \"text\": \"ok\"}]}", 22)]
    [InlineData("a    b\n\n\nc\t\td   ", 8)]
    [InlineData("1234567890 3.14159 0042", 12)]
    [InlineData("!!!???...---***///\\\\\\", 8)]
    [InlineData("<|endoftext|> and <|im_start|>", 14)]
    [InlineData("hahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahahaha", 33)]
    [InlineData("https://example.com/path?query=value&other=1#frag", 14)]
    [InlineData("a", 1)]
    [InlineData("\u4e2d", 1)]
    [InlineData("na\u00efve caf\u00e9 r\u00e9sum\u00e9 \u00fcber", 6)]
    [InlineData("\u041f\u0440\u0438\u0432\u0435\u0442, \u043c\u0438\u0440!", 5)]
    [InlineData("\u0645\u0631\u062d\u0628\u0627 \u0628\u0627\u0644\u0639\u0627\u0644\u0645", 4)]
    [InlineData("pneumonoultramicroscopicsilicovolcanoconiosis", 15)]
    [InlineData("\n", 1)]
    [InlineData(" ", 1)]
    [InlineData("CamelCaseIdentifier snake_case_name SCREAMING_CASE", 10)]
    [InlineData("# Title\n\n- item one\n- item two\n\n**bold** and `code`\n", 18)]
    [InlineData("it's don't we've they'll I'm you'd she's", 7)]
    [InlineData("a\u3000b\u00a0c  \u2003d\n\u3000\n  x\u2009\u2009y", 15)]
    [InlineData("x\u0085y\u2028z\u2029 w\u000b\fv", 12)]
    [InlineData("It's HE'S He'Ll they'RE we'VE I'M she'D", 16)]
    [InlineData("It\u017fs he'\u017f fine", 7)]
    [InlineData("abcABC甲AbC中文BCD", 7)]
    [InlineData("a𐐀𐐻𝟚𝟛c\u0301", 17)]
    [InlineData("🔥🤺𐐀", 7)]
    [InlineData("one\t  /world///\r\n", 6)]
    public void CountsOrdinaryText(string text, int expected) => Assert.Equal(expected, O200kCounter.Count(text));

    [Fact]
    public void EmbeddedRanksMatchTheCompleteAndroidVocabulary()
    {
        using var stream = typeof(O200kCounter).Assembly.GetManifestResourceStream("O200kBase.br");
        Assert.NotNull(stream);
        using var decoded = new BrotliStream(stream, CompressionMode.Decompress);
        Assert.Equal("bac143fe7fe950090c6e4ed9a2f80de5412a92495758b52becbbe5a7eea25ecb",
            Convert.ToHexStringLower(SHA256.HashData(decoded)));
    }

    [Fact]
    public void LongPiecesSplitAtTheSameByteBoundariesAsAndroid()
    {
        Assert.Equal(345, O200kCounter.Count(new string('中', 342)));
        Assert.Equal(801, O200kCounter.Count(string.Concat(Enumerable.Repeat("abcde", 400))));
        Assert.Equal(129, O200kCounter.Count(new string('a', 1025)));
    }

    [Fact]
    public async Task EqualStringsFromConcurrentCallersReuseExactCounts()
    {
        var text = string.Concat(Enumerable.Repeat("hello world!", 100));
        var counts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => O200kCounter.Count(new string(text.AsSpan())), TestContext.Current.CancellationToken)));
        Assert.All(counts, count => Assert.Equal(300, count));
    }
}
