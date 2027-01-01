using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed record VoiceDraft(ComposerSession Editor, DraftAttachment[] Attachments, string Pair, string? Model);
internal sealed record SpokenSubmission(VoiceCall Call, VoiceDraft Draft, VoiceTurnInput Input, CancellationToken Token);

// This object owns exactly one physical call. Audio callbacks retain only this
// call and its tokens. No callback looks up a later call on the window.
internal sealed class VoiceCall(VoiceProfile input, VoiceProfile output, VoiceCallPreferences preferences,
    ISpeechService speech, VoiceFillerAudio fillerAudio, CallAudio.Spectrum spectrum, CancellationToken lifetime)
{
    public VoiceProfile Input => input;
    public VoiceProfile Output => output;
    public VoiceCallPreferences Preferences => preferences;
    public readonly VoiceVisionSession Vision = new();
    private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    public bool Stopped => stop.IsCancellationRequested;
    public CancellationToken Token => stop.Token;
    public bool Connected { get; private set; }
    public event Action? Changed;
    public event Action<string>? Notice;
    public event Action? SpeechStarted;
    public event Action<VoiceDraft, string, bool, CancellationToken>? Transcript;
    public void End()
    {
        try { if (!Stopped) stop.Cancel(); }
        finally { Vision.Stop(); }
    }
    private readonly VoiceTurnDetector Detector = new(preferences, input.MaxSeconds);
    private VoiceTurnCollector Turns = null!;
    public VoiceDraft? Draft;
    private volatile int CaptureEpoch;
    public volatile bool Playing, Muted, Waiting, Capturing;
    private volatile int Pending;
    public bool Processing => Turns?.Processing == true;
    private bool Hold => Capturing || Processing;
    private VoiceReplyReader? Reader;
    private Task Playback = Task.CompletedTask;
    private Task NextSynthesis = Task.CompletedTask;
    private CancellationTokenSource? Reply;
    private CancellationTokenSource? Filler;

    private CancellationToken StartReply()
    {
        Interrupt();
        Reply = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        return Reply.Token;
    }

    private CancellationToken StartFiller(CancellationToken token)
    {
        Filler = CancellationTokenSource.CreateLinkedTokenSource(token);
        return Filler.Token;
    }

    public void SetMuted(bool muted)
    {
        if (Stopped || Muted == muted) return;
        lock (Detector)
        {
            Muted = muted;
            CaptureEpoch++;
            Detector.Reset();
            Capturing = false;
        }
        Draft = null;
        Turns.Reset();
    }

    private void StopFiller()
    {
        Waiting = false;
        Filler?.Cancel();
        Filler?.Dispose();
        Filler = null;
    }

    public void Interrupt()
    {
        Reader = null;
        Pending = 0;
        StopFiller();
        Reply?.Cancel();
        Reply?.Dispose();
        Reply = null;
        NextSynthesis = Task.CompletedTask;
    }

    private CancellationTokenSource? capture;
    private string microphone = "auto";
    private volatile string speaker = "auto";

    internal void SelectDevice(bool output, string id)
    {
        if (Stopped) return;
        if (output) { speaker = id; return; }
        if (microphone == id) return;
        microphone = id;
        capture?.Cancel();
        lock (Detector)
        {
            CaptureEpoch++;
            Detector.Reset();
            Capturing = false;
        }
        Draft = null;
        Turns.Reset();
    }

    public async Task CaptureAsync(ICallAudio audio, string device, string outputDevice = "auto")
    {
        microphone = device;
        speaker = outputDevice;
        Turns = new VoiceTurnCollector(
            (wave, token) => Input.Cloud
                ? speech.TranscribeSpeechAsync(Input, wave, token)
                : audio.RecognizeAsync(Input, wave, token),
            (text, interrupted, token) =>
            {
                if (!Stopped && Draft is { } draft) Transcript?.Invoke(draft, text, interrupted, token);
            },
            () => { if (!Stopped) Notice?.Invoke(Get("Unable to record audio")); }, Token);
        try
        {
            while (!Stopped)
            {
                using var next = capture = CancellationTokenSource.CreateLinkedTokenSource(Token);
                try
                {
                    await audio.CaptureAsync(microphone, (frame, epoch) =>
                        !next.IsCancellationRequested && OnFrame(frame, epoch), next.Token, () => CaptureEpoch, () =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (Stopped || next.IsCancellationRequested || capture != next) return;
                            Connected = true;
                            Changed?.Invoke();
                        }));
                    if (!next.IsCancellationRequested) break;
                }
                catch (OperationCanceledException) when (next.IsCancellationRequested) { }
                finally { capture = null; }
            }
        }
        catch (OperationCanceledException) when (Stopped) { }
        catch (Exception) { if (!Stopped) Notice?.Invoke(Get("Unable to record audio")); }
        finally
        {
            Connected = false;
            try { End(); }
            finally
            {
                Turns.Dispose();
                Interrupt();
                // The last playback awaits all preceding clips, even if interrupted.
                // Keep the device lease until the native player has actually exited.
                try { await Playback; }
                finally { stop.Dispose(); }
            }
        }
    }

    private bool OnFrame(byte[] frame, int epoch)
    {
        lock (Detector)
        {
            if (Stopped) return false;
            if (epoch != CaptureEpoch || Muted) return true;
            bool before = Detector.Speaking;
            bool interrupted = Playing || Waiting || Pending > 0;
            var audio = Detector.Push(frame, Playing);
            bool speaking = Capturing = Detector.Speaking;
            spectrum(frame, VoiceAudio.Rate, false);
            if (before == speaking) return true;
            Dispatcher.UIThread.Post(() =>
            {
                if (Stopped || epoch != CaptureEpoch || Muted) return;
                if (speaking)
                {
                    if (!Turns.Active) SpeechStarted?.Invoke();
                    Turns.Begin(interrupted);
                }
                else _ = Turns.EndAsync(audio);
                Changed?.Invoke();
            });
        }
        return true;
    }

    private void Meter(ReadOnlySpan<byte> pcm, int rate, bool playback)
    {
        if (!Stopped && !Muted) spectrum(pcm, rate, playback);
    }

    public async Task FollowReplyAsync(SendReceipt receipt, Func<DurableGraphSnapshot?> current, Func<Task> reload)
    {
        if (Stopped) return;
        var token = StartReply();
        try
        {
            var run = receipt.Run;
            if (run == null && receipt.QueuedVoiceRun is { } queued)
                run = await queued.WaitAsync(token);
            if (run == null || !await run.Acceptance.WaitAsync(token) || token.IsCancellationRequested) return;
            Reader = new VoiceReplyReader(run.Identity.RunId);
            Waiting = true;
            if (Preferences.ThinkingSound != "OFF" && !run.Completion.IsCompleted)
            {
                Playback = PlayVoiceFillerAsync(Playback, StartFiller(token));
            }
            Observe(current());
            var result = await run.Completion.WaitAsync(token);
            if (token.IsCancellationRequested) return;
            StopFiller();
            if (result.Status != Agora.Runtime.RunStatus.Completed || !result.Persisted || result.Error != null)
                Interrupt();
            else if (Reader != null)
                await reload();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Interrupt(); }
    }

    private async Task PlayVoiceFillerAsync(Task previous, CancellationToken token)
    {
        try
        {
            await previous;
            await Task.Delay(Preferences.DelayMs, token);
            var audio = VoiceAudio.Chime();
            if (Preferences.ThinkingSound == "SENTENCE")
            {
                var lines = VoiceFillerAudio.Lines(Preferences, Input);
                var line = fillerAudio.Next(lines);
                var path = fillerAudio.PathFor(Output, line);
                if (File.Exists(path)) audio = await File.ReadAllBytesAsync(path, token);
                else if (!Output.Cloud)
                    audio = await CallAudio.SynthesizeAsync(speech, Output, line, token);
            }
            token.ThrowIfCancellationRequested();
            Playing = true;
            await CallAudio.PlayAsync(audio, token, () => Hold, Meter, device: speaker);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Optional filler must never interrupt the actual reply.
            System.Diagnostics.Trace.TraceWarning("Voice filler unavailable: {0}", error.GetType().Name);
        }
        finally { Playing = false; }
    }

    public void Observe(DurableGraphSnapshot? graph, StoredMessage? patch = null)
    {
        if (Reply is not { } reply || Reader is not { } reader || graph == null || reply.IsCancellationRequested) return;
        var run = graph.Runs.FirstOrDefault(item => item.Id == reader.RunId);
        if (run is null) return;
        if (run.Status is Agora.Runtime.RunStatus.Stopping or Agora.Runtime.RunStatus.Stopped or Agora.Runtime.RunStatus.Failed)
        {
            Interrupt();
            return;
        }
        var rows = patch == null ? DesktopRuntime.SelectedMessages(graph) : [patch];
        foreach (var row in rows)
        {
            foreach (var chunk in reader.Update(row))
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Playback = PlayVoiceReplyAsync(Playback, NextSynthesis, ready, chunk, reply.Token);
                NextSynthesis = ready.Task;
            }
        }
        if (reader.HasText || !run.IsLive) StopFiller();
        if (!run.IsLive) Reader = null;
    }

    private async Task PlayVoiceReplyAsync(Task previous, Task previousStarted,
        TaskCompletionSource started, string plain, CancellationToken token)
    {
        Pending++;
        bool playing = false;
        try
        {
            // Permit exactly one sentence of lookahead. Playback always remains serial.
            await previousStarted.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await CallAudio.SpeakAsync(speech, Output, plain, previous, () =>
            {
                if (!token.IsCancellationRequested) playing = Playing = true;
                started.TrySetResult();
            }, () => Hold, Meter, token, () => speaker);
        }
        catch (Exception) { if (!token.IsCancellationRequested) Notice?.Invoke(Get("Unable to play speech")); }
        finally
        {
            if (playing) Playing = false;
            await previous;
            started.TrySetResult();
            if (!token.IsCancellationRequested) Pending--;
        }
    }
}
