using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Agora.Execution;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class VoiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static VoiceProfile Profile(string protocol = "openai") => new("same-id", "Speech", "CLOUD",
        protocol, "custom", "https://example.invalid/v1", "demo", "en-US", "Agora,AGENTS,Agora");

    [Fact]
    public async Task ProfileSelectionAndKeyScopeAreIndependentOfOtherEngines()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var p = Profile();
        Assert.False(runtime.ReadVoice(false).Usable);
        runtime.SaveVoice(false, p, "speech-secret");
        runtime.SaveVoice(true, p, "voice-secret");
        var system = new VoiceProfile("other", "Windows", "SYSTEM");
        runtime.SaveVoice(false, system, null);
        Assert.DoesNotContain("-secret", runtime.Settings.Read().Json);
        Assert.True(runtime.HasVoiceKey(false, p));
        Assert.True(runtime.HasVoiceKey(true, p));
        runtime.Settings.Update(root => root["speechRecognitionEnabled"] = true);
        Assert.True(runtime.ReadVoice(false).Usable);
        Assert.Equal(p, runtime.ReadVoice(false).Active);
        Assert.False(runtime.ReadVoice(true).Usable);
        runtime.SelectVoice(false, system.Id);
        Assert.Equal(system, runtime.ReadVoice(false).Active);
        runtime.DeleteVoice(false, system.Id);
        Assert.Equal(p, runtime.ReadVoice(false).Active);
        runtime.SaveVoice(false, p with { Name = "Renamed" }, null);
        Assert.True(runtime.HasVoiceKey(false, p));
        var changed = p with { BaseUrl = "https://other.invalid/api" };
        runtime.SaveVoice(false, changed, null);
        Assert.False(runtime.HasVoiceKey(false, p));
        Assert.False(runtime.HasVoiceKey(false, changed));
        Assert.True(runtime.HasVoiceKey(true, p));
        runtime.DeleteVoice(true, p.Id);
        Assert.False(runtime.HasVoiceKey(true, p));
        Assert.Throws<ArgumentException>(() => runtime.SaveVoice(false, p with { Type = "LOCAL" }, null));
        Assert.Throws<ArgumentException>(() => runtime.SaveVoice(false, p with { BaseUrl = "https://u:s@example.invalid" }, "secret"));
        Assert.Throws<ArgumentException>(() => runtime.SaveVoice(false, p with { BaseUrl = "https://example.invalid/?key=s" }, "secret"));
    }

    [Theory]
    [InlineData("openai", "audio/transcriptions", "Authorization", """{"text":"hello"}""")]
    [InlineData("deepseek", "tools/asr", "Authorization", """{"text":"hello"}""")]
    [InlineData("elevenlabs", "speech-to-text", "xi-api-key", """{"text":"hello"}""")]
    [InlineData("deepgram", "listen", "Authorization", """{"results":{"channels":[{"alternatives":[{"transcript":"hello"}]}]}}""")]
    [InlineData("gemini", "models/demo:generateContent", "x-goog-api-key", """{"candidates":[{"content":{"parts":[{"thought":true,"text":"skip"},{"text":"hello"}]}}]}""")]
    [InlineData("dashscope", "chat/completions", "Authorization", """{"choices":[{"message":{"content":"hello"}}]}""")]
    public async Task SpeechRecognitionProtocol(string protocol, string route, string header, string response)
    {
        using var http = new HttpClient(new MockHttp(request =>
        {
            Assert.Equal("/v1/" + route, request.RequestUri!.AbsolutePath);
            Assert.Contains("demo-key", request.Headers.GetValues(header).Single());
            Assert.DoesNotContain("demo-key", request.RequestUri.AbsoluteUri);
            if (protocol == "deepgram") Assert.Contains("keyterm=Agora", request.RequestUri.Query);
            return Json(response);
        }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Assert.Equal("hello", await runtime.TranscribeSpeechAsync(Profile(protocol), VoiceAudio.Chime(), Token, "demo-key"));
    }

    [Theory]
    [InlineData("deepseek", "tools/tts", "Authorization")]
    [InlineData("elevenlabs", "text-to-speech/JBFqnCBsd6RMkjVDRZzb/stream", "xi-api-key")]
    [InlineData("openai", "audio/speech", "Authorization")]
    [InlineData("gemini", "models/demo:generateContent", "x-goog-api-key")]
    [InlineData("dashscope", "services/aigc/multimodal-generation/generation", "Authorization")]
    public async Task SpeechSynthesisProtocol(string protocol, string route, string header)
    {
        byte[] expected = [1, 2, 3, 4];
        using var http = new HttpClient(new MockHttp(request =>
        {
            Assert.Equal("/v1/" + route, request.RequestUri!.AbsolutePath);
            Assert.Contains("demo-key", request.Headers.GetValues(header).Single());
            Assert.DoesNotContain("demo-key", request.RequestUri.AbsoluteUri);
            return protocol switch
            {
                "gemini" => Json("""{"candidates":[{"content":{"parts":[{"inlineData":{"data":"AQIDBA=="}}]}}]}"""),
                "dashscope" => Json("data: {\"output\":{\"audio\":{\"data\":\"AQI=\"}}}\n\ndata: {\"output\":{\"audio\":{\"data\":\"AwQ=\"}}}\n\ndata: [DONE]\n", "text/event-stream"),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(expected) }
            };
        }));
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        var result = new List<byte>();
        await foreach (var data in runtime.SynthesizeSpeechAsync(Profile(protocol), "hello", Token, "demo-key")) result.AddRange(data);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task DashScopeDownloadIsRestrictedAndNeverInheritsCredentials()
    {
        byte[] wave = VoiceAudio.Chime();
        var url = "https://demo.oss-cn-shanghai.aliyuncs.com/demo.wav?signature=fake";
        int downloads = 0;
        using var http = new HttpClient(new MockHttp(request =>
        {
            if (request.Method == HttpMethod.Post) return Json("{\"output\":{\"audio\":{\"url\":\"" + url + "\"}}}");
            Assert.Equal(url, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            downloads++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(wave) };
        }));
        async Task<byte[]> Run()
        {
            var result = new List<byte>();
            await foreach (var bytes in VoiceTransport.SynthesizeAsync(http, Profile("dashscope"), "demo-key", "hello", Token))
                result.AddRange(bytes);
            return result.ToArray();
        }
        Assert.Equal(wave, await Run());
        url = "https://127.0.0.1/private";
        await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public void SilenceGatePlaybackInterruptionAndWaveHeader()
    {
        var options = new VoiceCallPreferences(true, "MEDIUM", "FAST", "SENTENCE", 1500, "AUTO");
        var turn = new VoiceTurnDetector(options, 60);
        var quiet = new byte[VoiceAudio.FrameBytes];
        var speech = Enumerable.Repeat((byte)18, VoiceAudio.FrameBytes).ToArray();
        for (int i = 0; i < 50; i++) Assert.Null(turn.Push(quiet, false));
        for (int i = 0; i < 20; i++) Assert.Null(turn.Push(speech, true));
        Assert.True(turn.Speaking);
        Assert.True(turn.Interrupted);
        for (int i = 0; i < 54; i++) Assert.Null(turn.Push(quiet, true));
        var audio = Assert.IsType<byte[]>(turn.Push(quiet, true));
        Assert.False(turn.Speaking);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(audio, 0, 4));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(audio.AsSpan(24)));
        Assert.Equal(audio.Length - 44, BinaryPrimitives.ReadInt32LittleEndian(audio.AsSpan(40)));
        var muted = new VoiceTurnDetector(options with { BargeIn = false }, 60);
        for (int i = 0; i < 80; i++) Assert.Null(muted.Push(speech, true));
        Assert.False(muted.Speaking);
    }

    [Fact]
    public void OnlyCompleteSpeechCanIntervene()
    {
        Assert.Equal(VoiceInterruption.Resume, VoiceTurnDetector.Classify("好的。"));
        Assert.Equal(VoiceInterruption.Resume, VoiceTurnDetector.Classify("  [BLANK_AUDIO] "));
        Assert.False(VoiceTurnDetector.IsSpeech("【杂音】"));
        Assert.True(VoiceTurnDetector.IsSpeech("音乐"));
        Assert.Equal(VoiceInterruption.Stop, VoiceTurnDetector.Classify("Hold on!"));
        Assert.Equal(VoiceInterruption.Send, VoiceTurnDetector.Classify("Wait, change that to two"));
        Assert.Equal("hello", VoiceTransport.Transcript("gemini",
            JsonNode.Parse("""{"steps":[{"type":"model_output","content":[{"text":"hello"}]}]}""")!));
    }

    [Fact]
    public void SpeechDropsCodeMathUrlsAndPrivateReferencesDuringStreaming()
    {
        const string first = "## Hello **world**. Check [this](https://example.invalid).\n~~~php\nprivate";
        const string second = first + "\n~~~\n$$hidden$$\n![secret](https://example.invalid)\n音乐。";
        var clean = VoiceSpeechText.Clean(first, false);
        Assert.Equal("Hello world. Check this.", clean);
        int index = 0;
        Assert.Equal(["Hello world."], VoiceSpeechText.Chunks(clean, ref index, false, true));
        var finished = VoiceSpeechText.Clean(second);
        Assert.Equal(["Check this.", "音乐。"], VoiceSpeechText.Chunks(finished, ref index, true, true));
        Assert.Empty(VoiceSpeechText.Chunks(finished, ref index, true, true));
        Assert.False(VoiceSpeechText.HasSpeech("😊!?"));
        Assert.True(VoiceSpeechText.HasSpeech("𠮷"));
        Assert.Equal("See", VoiceSpeechText.Clean("See [label](https://unfinished", false));
    }

    private static HttpResponseMessage Json(string value, string mime = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, mime) };

    private sealed class MockHttp(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handle(request));
    }
}
