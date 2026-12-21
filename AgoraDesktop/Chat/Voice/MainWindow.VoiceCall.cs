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

public partial class MainWindow
{
    private sealed record VoiceDraft(string Owner, long Epoch, string[] Attachments, string Pair, string? Model);
    private sealed record SpokenSubmission(VoiceCall Call, VoiceDraft Draft, VoiceTurnInput Input, CancellationToken Token);

    private sealed class VoiceCall(VoiceProfile input, VoiceProfile output, VoiceCallPreferences preferences)
    {
        public VoiceProfile Input => input;
        public VoiceProfile Output => output;
        public VoiceCallPreferences Preferences => preferences;
        public readonly CancellationTokenSource Stop = new();
        public readonly VoiceTurnDetector Detector = new(preferences, input.MaxSeconds);
        public VoiceTurnCollector Turns = null!;
        public VoiceDraft? Draft;
        public volatile int CaptureEpoch;
        public volatile bool Playing, Muted, Waiting, Capturing;
        public volatile int Pending;
        public bool Processing => Turns.Processing;
        public bool Hold => Capturing || Processing;
        public VoiceReplyReader? Reader;
        public Task Playback = Task.CompletedTask;
        public Task NextSynthesis = Task.CompletedTask;
        public CancellationTokenSource? Reply, Filler;

        public void SetMuted(bool muted)
        {
            if (Muted == muted) return;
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

        public void StopFiller()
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
    }

    private VoiceCall? _voiceCall;
    private CancellationTokenSource? _voiceConnecting;

    private async Task RunVoiceCallAsync()
    {
        if (_voiceConnecting != null || _voiceCall != null || _voiceCapture != null || !EmptyComposer ||
            _graph?.Runs.Any(r => r.IsLive) == true || _queued.Length > 0 || _configuration == null) return;
        _voiceRead?.Cancel();
        using var connecting = _voiceConnecting = new CancellationTokenSource();
        UpdateCommands();
        try
        {
            var (stt, tts, preferences) = await Task.Run(() =>
                (_runtime.ReadVoice(false), _runtime.ReadVoice(true), _runtime.ReadVoiceCall()), connecting.Token);
            if (connecting.IsCancellationRequested || _windowClosed || !EmptyComposer || _configuration == null ||
                _graph?.Runs.Any(r => r.IsLive) == true || _queued.Length > 0 ||
                stt is not { Enabled: true, Active: { } input } || tts is not { Enabled: true, Active: { } output }) return;
            await CaptureVoiceCallAsync(new VoiceCall(input, output, preferences), stt.InputDevice);
        }
        catch (OperationCanceledException) when (connecting.IsCancellationRequested) { }
        catch (Exception) { if (!_windowClosed) Notice(Get("Unable to record audio")); }
        finally
        {
            _voiceConnecting = null;
            if (!_windowClosed) UpdateCommands();
        }
    }

    private async Task CaptureVoiceCallAsync(VoiceCall call, string device)
    {
        _voiceCall = call;
        call.Turns = new VoiceTurnCollector(
            (wave, token) => WindowsVoiceAudio.RecognizeAsync(_runtime, call.Input, wave, token),
            (text, interrupted, token) =>
            {
                if (call.Draft is { } draft) _ = VoiceTurnAsync(call, draft, text, interrupted, token);
            },
            () => Notice(Get("Unable to record audio")), call.Stop.Token);
        _runtime.SetVoiceCall(_conversationId);
        _windowsNotifications?.Clear(_conversationId);
        UpdateCommands();
        try
        {
            await WindowsVoiceAudio.CaptureAsync(device, (frame, epoch) =>
            {
                lock (call.Detector)
                {
                    if (epoch != call.CaptureEpoch || call.Muted) { return true; }
                    bool before = call.Detector.Speaking;
                    bool interrupted = call.Playing || call.Waiting || call.Pending > 0;
                    var audio = call.Detector.Push(frame, call.Playing);
                    bool speaking = call.Capturing = call.Detector.Speaking;
                    UpdateVoiceSpectrum(frame, VoiceAudio.Rate, false);
                    if (before == speaking) return true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_voiceCall != call || epoch != call.CaptureEpoch || call.Muted || call.Stop.IsCancellationRequested) return;
                        if (speaking)
                        {
                            if (!call.Turns.Active) call.Draft = SnapshotVoiceDraft();
                            call.Turns.Begin(interrupted);
                        }
                        else _ = call.Turns.EndAsync(audio);
                        PaintCallState(call);
                    });
                }
                return true;
            }, call.Stop.Token, () => call.CaptureEpoch, () => Dispatcher.UIThread.Post(() =>
            {
                if (_windowClosed || _voiceCall != call || call.Stop.IsCancellationRequested) return;
                _voiceConnecting = null;
                UpdateCommands();
            }));
        }
        catch (OperationCanceledException) when (call.Stop.IsCancellationRequested) { }
        catch (Exception) { if (!call.Stop.IsCancellationRequested) Notice(Get("Unable to record audio")); }
        finally
        {
            call.Stop.Cancel();
            call.Turns.Dispose();
            call.Interrupt();
            StopVoiceVision();
            _voiceCall = null;
            _runtime.SetVoiceCall(null);
            call.Stop.Dispose();
        }
    }

    private VoiceDraft? SnapshotVoiceDraft() =>
        string.IsNullOrWhiteSpace(DraftInput.Text) && !ComposerLocked && _queued.Length == 0
            ? new(_draftOwner, _draftEpoch, _composerDraft.Attachments.Select(a => a.Id).ToArray(),
                _draftOwner == "new-chat" ? _runtime.Store.NewChatSync.Choice(_composerDraft) : "", _presentedModel)
            : null;

    private bool VoiceDraftMatches(VoiceCall call, VoiceDraft draft, CancellationToken token) =>
        !token.IsCancellationRequested && _voiceCall == call && !call.Muted && !_windowClosed && !_closingRuntime &&
        _draftOwner == draft.Owner && _draftEpoch == draft.Epoch && _presentedModel == draft.Model &&
        !ConversationSwitching && !_selectingModel && !_loadingConversation && _configuration != null &&
        _queued.Length == 0 && string.IsNullOrWhiteSpace(DraftInput.Text) &&
        (_draftOwner != "new-chat" || _runtime.Store.NewChatSync.Choice(_composerDraft) == draft.Pair) &&
        draft.Attachments.SequenceEqual(_composerDraft.Attachments.Select(a => a.Id));

    private bool VoiceDraftMatches(SpokenSubmission spoken, FrozenComposerInput frozen) =>
        VoiceDraftMatches(spoken.Call, spoken.Draft, spoken.Token) && string.IsNullOrWhiteSpace(frozen.Text) &&
        spoken.Draft.Attachments.SequenceEqual(frozen.Attachments.Select(a => a.Id)) &&
        (frozen.SyncPair == null || spoken.Draft.Pair == frozen.SyncPair);

    private async Task VoiceTurnAsync(VoiceCall call, VoiceDraft draft, string transcript, bool interrupted, CancellationToken token)
    {
        try
        {
            if (!VoiceDraftMatches(call, draft, token)) return;
            var intent = interrupted ? VoiceTurnDetector.Classify(transcript) : VoiceInterruption.Send;
            if (intent == VoiceInterruption.Resume) return;
            call.Interrupt();
            if (intent == VoiceInterruption.Stop) return;
            if (_graph?.Runs.Any(r => r.IsLive) == true)
            {
                await _runtime.Host.OpenConversation(_conversationId).StopAsync();
                if (token.IsCancellationRequested) return;
                await ReloadAsync();
            }
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            byte[]? jpeg = await CaptureVoiceFrameAsync(token);
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            _runtime.SetVoiceCall(_conversationId, interrupted ? "interrupted" : null);
            await SubmitComposerAsync(new SpokenSubmission(call, draft, new VoiceTurnInput(transcript, jpeg), token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to record audio")); }
    }

    private async Task FollowVoiceReplyAsync(VoiceCall call, SendReceipt receipt)
    {
        if (_voiceCall != call || call.Stop.IsCancellationRequested) return;
        call.Interrupt();
        call.Reply = CancellationTokenSource.CreateLinkedTokenSource(call.Stop.Token);
        var token = call.Reply.Token;
        try
        {
            var run = receipt.Run;
            if (run == null && receipt.QueuedVoiceRun is { } queued)
                run = await queued.WaitAsync(token);
            if (run == null || !await run.Acceptance.WaitAsync(token) || token.IsCancellationRequested) return;
            call.Reader = new VoiceReplyReader(run.Identity.RunId);
            call.Waiting = true;
            if (call.Preferences.ThinkingSound != "OFF" && !run.Completion.IsCompleted)
            {
                call.Filler = CancellationTokenSource.CreateLinkedTokenSource(token);
                call.Playback = PlayVoiceFillerAsync(call, call.Playback, call.Filler.Token);
            }
            ObserveVoiceReply();
            var result = await run.Completion.WaitAsync(token);
            if (token.IsCancellationRequested) return;
            call.StopFiller();
            if (result.Status != Agora.Runtime.RunStatus.Completed || !result.Persisted || result.Error != null)
                call.Interrupt();
            else if (call.Reader != null)
                await ReloadAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) call.Interrupt(); }
    }
    private async Task PlayVoiceFillerAsync(VoiceCall call, Task previous, CancellationToken token)
    {
        try
        {
            await previous;
            await Task.Delay(call.Preferences.DelayMs, token);
            var audio = VoiceAudio.Chime();
            if (call.Preferences.ThinkingSound == "SENTENCE")
            {
                var lines = FillerLines(call.Preferences, call.Input);
                var line = lines[_nextFiller++ % lines.Length];
                var path = VoiceFillerPath(call.Output, line);
                if (File.Exists(path)) audio = await File.ReadAllBytesAsync(path, token);
                else if (!call.Output.Cloud)
                    audio = await WindowsVoiceAudio.SynthesizeAsync(_runtime, call.Output, line, token);
            }
            token.ThrowIfCancellationRequested();
            call.Playing = true;
            await WindowsVoiceAudio.PlayAsync(audio, token, () => call.Hold, UpdateVoiceSpectrum);
        }
        catch (Exception) { /* Optional filler must never interrupt the actual reply. */ }
        finally { call.Playing = false; }
    }

    private void ObserveVoiceReply(StoredMessage? patch = null)
    {
        if (_voiceCall is not { Reply: { } reply, Reader: { } reader } call ||
            _graph == null || reply.IsCancellationRequested) return;
        var run = _graph.Runs.FirstOrDefault(item => item.Id == reader.RunId);
        if (run is null) return;
        if (run.Status is Agora.Runtime.RunStatus.Stopping or Agora.Runtime.RunStatus.Stopped or Agora.Runtime.RunStatus.Failed)
        {
            call.Interrupt();
            return;
        }
        var rows = patch == null ? DesktopRuntime.SelectedMessages(_graph) : [patch];
        foreach (var row in rows)
        {
            foreach (var chunk in reader.Update(row))
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                call.Playback = PlayVoiceReplyAsync(call, call.Playback, call.NextSynthesis, ready, chunk, reply.Token);
                call.NextSynthesis = ready.Task;
            }
        }
        if (reader.HasText || !run.IsLive) call.StopFiller();
        if (!run.IsLive) call.Reader = null;
    }

    private async Task PlayVoiceReplyAsync(VoiceCall call, Task previous, Task previousStarted,
        TaskCompletionSource started, string plain, CancellationToken token)
    {
        call.Pending++;
        bool playing = false;
        try
        {
            // Permit exactly one sentence of lookahead. Playback always remains serial.
            await previousStarted.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await WindowsVoiceAudio.SpeakAsync(_runtime, call.Output, plain, previous, () =>
            {
                playing = call.Playing = true;
                started.TrySetResult();
            }, () => call.Hold, UpdateVoiceSpectrum, token);
        }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to play speech")); }
        finally
        {
            if (playing) call.Playing = false;
            await previous;
            started.TrySetResult();
            if (!token.IsCancellationRequested) call.Pending--;
        }
    }
}
