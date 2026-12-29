using Agora.Execution;
using Xunit;
using static Agora.Execution.VoiceDeviceSession.Mode;

namespace Agora.Runtime.Tests;

public sealed class VoiceDeviceSessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Call)]
    [InlineData(Dictation)]
    public async Task RecordingCancelsReadingAndWaitsForThePhysicalOutputToRelease(VoiceDeviceSession.Mode mode)
    {
        var session = new VoiceDeviceSession();
        using var reader = session.TryBegin(Reading)!;
        bool revokedBeforeCallback = false;
        using var registration = reader.Token.Register(() => revokedBeforeCallback = !reader.Current);
        using var input = session.TryBegin(mode)!;
        Assert.True(revokedBeforeCallback);
        Assert.False(input.Ready.IsCompleted);
        Assert.Null(session.TryBegin(Reading));
        Assert.Null(session.TryBegin(Call));
        Assert.Null(session.TryBegin(Dictation));
        reader.Dispose();
        await input.Ready.WaitAsync(Token);
        Assert.True(input.Current);
        Assert.Equal(mode, session.Current);
        session.Stop();
        Assert.False(input.Current);
        var closing = session.CloseAsync();
        Assert.False(closing.IsCompleted);
        input.Dispose();
        await closing.WaitAsync(Token);
        Assert.Null(session.TryBegin(Reading));
        Assert.Null(session.Current);
    }

    [Fact]
    public async Task RapidReadReplacementRetainsAllOlderDeviceReleasesDuringShutdown()
    {
        var session = new VoiceDeviceSession();
        using var first = session.TryBegin(Reading)!;
        using var second = session.TryBegin(Reading)!;
        using var third = session.TryBegin(Reading)!;
        Assert.False(first.Current);
        Assert.False(second.Current);
        Assert.True(third.Current);
        var close = session.CloseAsync();
        Assert.Same(close, session.CloseAsync());
        Assert.Null(session.TryBegin(Call));
        Assert.True(third.Token.IsCancellationRequested);
        third.Dispose();
        second.Dispose();
        Assert.False(close.IsCompleted);
        first.Dispose();
        await close.WaitAsync(Token);
    }
}
