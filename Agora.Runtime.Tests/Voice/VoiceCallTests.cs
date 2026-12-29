using System.Text.Json;
using Agora.Execution;
using Agora.Runtime;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class VoiceCallTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] Jpeg = [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x02, 0xff, 0xd9];

    [Fact]
    public async Task ClosedCollectorRejectsLateAudioAndCannotBeRearmedByMute()
    {
        var calls = 0;
        var notices = 0;
        var turns = new VoiceTurnCollector((_, _) =>
        {
            calls++;
            return Task.FromResult("late");
        }, (_, _, _) => notices++, () => notices++, Token);
        turns.Begin(false);
        turns.Dispose();
        Assert.False(turns.Active);
        await turns.EndAsync([1]);
        turns.Reset();
        turns.Begin(false);
        await turns.EndAsync([2]);
        turns.Dispose();
        Assert.False(turns.Active);
        Assert.False(turns.Processing);
        Assert.Equal(0, calls);
        Assert.Equal(0, notices);
    }

    [Fact]
    public async Task ClosingRevokesTheBatchBeforeRecognizerCancellationReenters()
    {
        var recognition = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        VoiceTurnCollector? collector = null;
        collector = new VoiceTurnCollector((_, ct) =>
        {
            calls++;
            ct.Register(() =>
            {
                collector!.Begin(true);
                recognition.TrySetResult("late");
            });
            return recognition.Task;
        }, (_, _, _) => Assert.Fail("Submitted after close"), () => Assert.Fail("Late failure notice"), Token);
        collector.Begin(false);
        var processing = collector.EndAsync([1]);
        collector.Dispose();
        await processing.WaitAsync(Token);
        Assert.Equal(1, calls);
        Assert.False(collector.Active);
        Assert.False(collector.Processing);
    }

    [Fact]
    public async Task MutingRevokesEvenAnUncooperativeRecognizerAndDropsQueuedAudio()
    {
        var old = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<string>();
        int calls = 0;
        CancellationToken capture = default;
        using var turns = new VoiceTurnCollector((_, ct) =>
        {
            if (++calls > 1) return Task.FromResult("new");
            capture = ct;
            return old.Task;
        }, (text, _, _) => submitted.Add(text), () => throw new InvalidOperationException(), Token);
        turns.Begin(true);
        var pending = turns.EndAsync([1]);
        turns.Begin(true);
        await turns.EndAsync([2]);
        turns.Reset();
        Assert.True(capture.IsCancellationRequested);
        turns.Begin(false);
        await turns.EndAsync([3]);
        old.TrySetResult("old");
        await pending.WaitAsync(Token);
        Assert.Equal(2, calls);
        Assert.Equal(["new"], submitted);
        Assert.False(turns.Processing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueWhileTranscribingSubmitsOnlyTheCompleteUtterance(bool secondFails)
    {
        var start = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<(string Text, bool Interrupted)>();
        int errors = 0;
        using var turns = new VoiceTurnCollector((audio, _) => audio[0] == 1 ? start.Task :
            secondFails ? Task.FromException<string>(new IOException()) : Task.FromResult("second"),
            (text, cut, _) => submitted.Add((text, cut)), () => errors++, Token);
        turns.Begin(true);
        var pending = turns.EndAsync([1]);
        turns.Begin(false);
        start.SetResult("first");
        await pending.WaitAsync(Token);
        Assert.Empty(submitted);
        await turns.EndAsync([2]);
        if (secondFails)
        {
            Assert.Empty(submitted);
            Assert.Equal(1, errors);
        }
        else Assert.Equal(("first\nsecond", true), Assert.Single(submitted));
    }

    [Fact]
    public void StreamThenFullReloadReadsEachSentenceOnceAndIgnoresOtherRunsAndTools()
    {
        var reader = new VoiceReplyReader("my-run");
        static StoredMessage Row(string text, StoredMessageStatus status = StoredMessageStatus.Thinking,
            string id = "reply", string run = "my-run") => new(id, "c", null, run, 1, StoredMessageRole.Model,
                status, 1, payload: new JsonObjectPayload(JsonSerializer.Serialize(new { text })));
        Assert.Empty(reader.Update(Row("Other answer. Another.", run: "other-run")));
        Assert.Empty(reader.Update(Row("Tool execution secret.", StoredMessageStatus.Success, "tool_1")));
        Assert.False(reader.HasText);
        Assert.Equal(["This is live."], reader.Update(Row("This is live. Contin")));
        Assert.True(reader.HasText);
        Assert.Empty(reader.Update(Row("This is live. Contin")));
        var final = Row("This is live. Continue", StoredMessageStatus.Success);
        Assert.Equal(["Continue"], reader.Update(final));
        Assert.Empty(reader.Update(final));
        Assert.Empty(reader.Update(Row("Do not read.", StoredMessageStatus.Error, "error")));
    }

    [Theory]
    [InlineData("LOW")]
    [InlineData("MEDIUM")]
    [InlineData("HIGH")]
    public void QuietPlaybackSpillDoesNotInterrupt(string sensitivity)
    {
        var detector = new VoiceTurnDetector(new(true, sensitivity, "FAST", "OFF", 1500, "AUTO"), 60);
        var frame = new byte[VoiceAudio.FrameBytes];
        for (int i = 0; i < frame.Length; i += 2) BitConverter.TryWriteBytes(frame.AsSpan(i), (short)580);
        Assert.InRange(VoiceAudio.Level(frame), -36, -34);
        for (int i = 0; i < 20; i++) detector.Push(frame, true);
        Assert.False(detector.Speaking);
        for (int i = 0; i < 6; i++) detector.Push(frame, false);
        Assert.True(detector.Speaking);
    }

    [Fact]
    public void BriefStopCueReachesRecognitionDuringPlayback()
    {
        var detector = new VoiceTurnDetector(new(true, "MEDIUM", "FAST", "OFF", 1500, "AUTO"), 60);
        var speech = Enumerable.Repeat((byte)18, VoiceAudio.FrameBytes).ToArray();
        var quiet = new byte[VoiceAudio.FrameBytes];
        for (int i = 0; i < 8; i++) detector.Push(speech, true);
        Assert.True(detector.Interrupted);
        for (int i = 0; i < 54; i++) detector.Push(quiet, true);
        Assert.NotNull(detector.Push(quiet, true));
        Assert.Equal(VoiceInterruption.Stop, VoiceTurnDetector.Classify("停！"));
    }

    [Fact]
    public async Task SingleFrameIsInlineAlongsideDraftAttachmentsAndNeverOfferedAsAFile()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        runtime.Settings.Update(root => root["localShellEnabled"] = true);
        var file = Path.Combine(paths.Root, "note.txt");
        await File.WriteAllTextAsync(file, "note", Token);
        await runtime.AddComposerFilesAsync("new-chat", [file], Token);
        var input = runtime.FreezeComposerInput("new-chat");
        await using var server = ResponseServer();
        var receipt = await runtime.SendComposerInputAsync(input, "vision", new(server.Endpoint, "model"),
            Token, voice: new("Explain this", Jpeg));
        Assert.Equal(RunStatus.Completed, (await receipt.Run!.Completion.WaitAsync(Token)).Status);
        var sent = await server.NextRequestAsync(Token);
        Assert.Contains("data:image/jpeg;base64," + Convert.ToBase64String(Jpeg), sent.Body);
        var row = runtime.Store.ReadSnapshot("vision")!.Messages.Single(m => m.Role == StoredMessageRole.User);
        var frame = row.Payload.Element.GetProperty("images")[0].GetString()!;
        Assert.True(File.Exists(frame));
        Assert.DoesNotContain(frame, sent.Body);
        Assert.Equal("Explain this", row.Payload.Element.GetProperty("text").GetString());
        Assert.Empty(runtime.ReadComposerDraft("new-chat").Attachments);
        runtime.Store.ReleaseVoiceFrame(frame);
        Assert.True(File.Exists(frame));
    }

    [Fact]
    public async Task RejectedSubmissionReclaimsFrameAndChangedDraftNeverSends()
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var frozen = runtime.FreezeComposerInput("new-chat");
        var config = new OpenAiChatConfiguration(new Uri("http://127.0.0.1:1"), "model");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.SendComposerInputAsync(frozen, "rejected", config, cancel.Token, voice: new("test", Jpeg),
                submitting: () => throw new OperationCanceledException(cancel.Token)));
        Assert.Empty(Directory.GetFiles(Path.Combine(paths.Root, "media"), "*.jpg", SearchOption.AllDirectories));
        runtime.WriteComposerText("new-chat", "Keep me");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.SendComposerInputAsync(frozen, "rejected", config, Token, voice: new("test", Jpeg)));
        Assert.Equal("Keep me", runtime.ReadComposerDraft("new-chat").Text);
        Assert.Null(runtime.Store.ReadSnapshot("rejected"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedVoiceIsBoundToTheClaimedRunOrReclaimedOnDiscard(bool discard)
    {
        var paths = DesktopRuntimeTests.Paths();
        await using var runtime = new DesktopRuntime(paths);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = ResponseServer(release.Task);
        var config = new OpenAiChatConfiguration(server.Endpoint, "model");
        var first = await runtime.SendOrQueueAsync("c", "first", config, Token);
        SendReceipt receipt;
        try
        {
            await server.NextRequestAsync(Token);
            receipt = await runtime.SendComposerInputAsync(runtime.FreezeComposerInput("c"), "c", config, Token,
                voice: new("second", Jpeg));
            Assert.True(receipt.Queued);
            Assert.NotNull(receipt.QueuedVoiceRun);
            Assert.False(receipt.QueuedVoiceRun.IsCompleted);
            if (discard)
                Assert.True(await runtime.Host.OpenConversation("c").RemoveQueuedAsync(receipt.QueueId!));
        }
        finally { release.TrySetResult(); }
        await first.Run!.Completion.WaitAsync(Token);
        var claimed = await receipt.QueuedVoiceRun.WaitAsync(Token);
        if (discard)
        {
            Assert.Null(claimed);
            Assert.Empty(Directory.GetFiles(Path.Combine(paths.Root, "media"), "*.jpg", SearchOption.AllDirectories));
        }
        else
        {
            Assert.NotNull(claimed);
            Assert.NotEqual(first.Run.Identity.RunId, claimed.Identity.RunId);
            Assert.Equal(RunStatus.Completed, (await claimed.Completion.WaitAsync(Token)).Status);
        }
    }

    [Fact]
    public async Task AudioStreamReassemblesSplitHeadersAndPcmSamplesBeforeEndOfStream()
    {
        static async IAsyncEnumerable<byte[]> Split(byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i += 3)
            {
                await Task.Yield();
                yield return bytes[i..Math.Min(bytes.Length, i + 3)];
            }
        }
        byte[] raw = Enumerable.Range(0, 20).Select(i => (byte)i).ToArray();
        var blocks = new List<SpeechAudioBlock>();
        await foreach (var block in VoiceSpeechStream.ReadAsync(Split(raw), Token)) blocks.Add(block);
        Assert.True(blocks.Count > 1);
        Assert.All(blocks, block =>
        {
            Assert.False(block.IsWave);
            Assert.Equal(0, block.Data.Length % 2);
        });
        Assert.Equal(raw, blocks.SelectMany(b => b.Data).ToArray());
        var wave = VoiceAudio.Wave(raw);
        blocks.Clear();
        await foreach (var block in VoiceSpeechStream.ReadAsync(Split(wave), Token)) blocks.Add(block);
        Assert.True(Assert.Single(blocks).IsWave);
        Assert.Equal(wave, blocks[0].Data);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var block in VoiceSpeechStream.ReadAsync(Split(raw[..^1]), Token)) { }
        });
    }

    private static LoopbackProviderServer ResponseServer(Task? release = null) => new(async (stream, token) =>
    {
        if (release != null) await release.WaitAsync(token);
        await LoopbackProviderServer.HeadersAsync(stream, token);
        await LoopbackProviderServer.WriteAsync(stream,
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", token);
    });
}
