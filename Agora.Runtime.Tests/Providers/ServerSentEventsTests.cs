using System.Text;
using System.Text.Json;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ServerSentEventsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(2048)]
    public async Task FragmentsPreserveUtf8BomMultilineAndAllLineEndings(int size)
    {
        using var stream = new FragmentedStream("\uFEFF: comment\r\nevent: delta\r\nid: abc\r\n" +
            "data: \u4f60\u597d\r\ndata: \ud83d\ude00\r\n\r\ndata:next\r\rdata: last\n\n", size);
        var events = await Read(stream);
        Assert.Equal(new[] { new ServerSentEvent("delta", "\u4f60\u597d\n\ud83d\ude00", "abc"),
            new ServerSentEvent("message", "next", "abc"), new ServerSentEvent("message", "last", "abc") }, events);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task FieldRulesKeepOneSpaceEmptyDataAndLastValidId()
    {
        using var stream = new FragmentedStream("unknown: ignored\nretry: 10\nid: first\n\n" +
            "id: bad\0id\nevent: ignored\nevent: custom\ndata:  two\ndata\n\n" +
            "id\nevent\ndata:\n\n", 1);
        Assert.Equal(new[] { new ServerSentEvent("custom", " two\n", "first"),
            new ServerSentEvent("message", "", "") }, await Read(stream));
    }

    [Theory]
    [InlineData("data: partial")]
    [InlineData("data: partial\n")]
    [InlineData(": heartbeat\n\n")]
    [InlineData("event: ignored\n\n")]
    public async Task NoDispatchWithoutDataAndBlankLine(string input)
    {
        using var stream = new FragmentedStream(input, 1);
        Assert.Empty(await Read(stream));
    }

    [Fact]
    public async Task OversizedEventsFailBeforeUnboundedAllocation()
    {
        using var stream = new FragmentedStream("data: 123456789", 1);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in ServerSentEvents.ReadAsync(stream, 8, TestContext.Current.CancellationToken)) { }
        });
    }

    [Fact]
    public async Task CancellationInterruptsBlockedReadAndDoesNotOwnInput()
    {
        using var stream = new BlockingStream();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var enumerator = ServerSentEvents.ReadAsync(stream,
            cancellationToken: cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var pending = enumerator.MoveNextAsync().AsTask();
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData("{\"error\":{\"message\":\" denied \"}}", "denied")]
    [InlineData("{\"error\":\"quota\"}", "quota")]
    [InlineData("{\"error\":42}", "42")]
    [InlineData("{\"message\":\"top\"}", "top")]
    [InlineData("{\"detail\":\"detail\"}", "detail")]
    [InlineData("\"root\"", "root")]
    [InlineData("  raw response  ", "raw response")]
    [InlineData("{}", "{}")]
    [InlineData(" \n ", "HTTP 429")]
    public void HttpErrorsDoNotDependOnContentType(string body, string expected)
    {
        var error = ProviderHttpError.Parse(429, body);
        Assert.Equal(ProviderFailureKind.Api, error.Kind);
        Assert.Equal(429, error.HttpStatus);
        Assert.Equal(expected, error.Message);
    }

    [Fact]
    public void ErrorDetailsAreBoundedAndJsonEventsOwnSnapshots()
    {
        Assert.Equal(4096, ProviderHttpError.Parse(500, new string('x', 5000)).Message.Length);
        ProviderStreamEvent.Usage usage;
        ProviderStreamEvent.Metadata metadata;
        ProviderToolCall call;
        using (var document = JsonDocument.Parse("{\"opaque\":{\"n\":7}}"))
        {
            usage = new(document.RootElement);
            metadata = new(document.RootElement);
            call = new("chat:0:tool:2", null, "tool", "{}", document.RootElement);
        }
        Assert.Equal(7, usage.Data.GetProperty("opaque").GetProperty("n").GetInt32());
        Assert.Equal(usage.Data.GetRawText(), metadata.Data.GetRawText());
        Assert.Equal(usage.Data.GetRawText(), call.Metadata.GetRawText());
        Assert.Throws<ArgumentException>(() => new ProviderToolCall(" ", null, "t", "{}", usage.Data));
    }

    private static async Task<List<ServerSentEvent>> Read(Stream stream)
    {
        var result = new List<ServerSentEvent>();
        await foreach (var item in ServerSentEvents.ReadAsync(stream)) result.Add(item);
        return result;
    }

    private sealed class FragmentedStream(string input, int size) : MemoryStream(Encoding.UTF8.GetBytes(input))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }

    private sealed class BlockingStream : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
