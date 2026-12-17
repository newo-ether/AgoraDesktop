using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using Avalonia.Interactivity;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private sealed class VoiceCall(VoiceProfile input, VoiceProfile output, VoiceCallPreferences preferences)
    {
        public VoiceProfile Input => input;
        public VoiceProfile Output => output;
        public VoiceCallPreferences Preferences => preferences;
        public readonly CancellationTokenSource Stop = new();
        public readonly Dictionary<string, int> Spoken = new();
        public volatile bool Playing, Hold, Muted, Waiting, Processing;
        public volatile int Pending;
        public bool Observing;
        public Task Playback = Task.CompletedTask;
        public CancellationTokenSource? Reply, Filler;

        public void Interrupt()
        {
            Observing = Waiting = false;
            Pending = 0;
            Filler?.Cancel();
            Filler?.Dispose();
            Filler = null;
            Reply?.Cancel();
            Reply?.Dispose();
            Reply = null;
        }
    }

    private VoiceCall? _voiceCall;

    private async Task RunVoiceCallAsync()
    {
        if (_voiceCall != null || _voiceCapture != null || !EmptyComposer || ShouldStop || _queued.Length > 0 ||
            _configuration == null || _runtime.ReadVoice(false) is not { Enabled: true, Active: { } input } stt ||
            _runtime.ReadVoice(true) is not { Enabled: true, Active: { } output }) return;
        _voiceRead?.Cancel();
        var call = _voiceCall = new VoiceCall(input, output, _runtime.ReadVoiceCall());
        _runtime.SetVoiceCall(_conversationId);
        UpdateCommands();
        var detector = new VoiceTurnDetector(call.Preferences, input.MaxSeconds);
        try
        {
            await WindowsVoiceAudio.CaptureAsync(stt.InputDevice, frame =>
            {
                _voiceLevel = call.Muted ? -100 : (float)VoiceAudio.Level(frame);
                if (call.Muted || call.Processing) { detector.Reset(); return true; }
                bool interruption = detector.Interrupted || call.Playing || call.Waiting || call.Pending > 0;
                var audio = detector.Push(frame, call.Playing);
                call.Hold = detector.Speaking || audio != null;
                if (audio != null)
                {
                    call.Processing = true;
                    Dispatcher.UIThread.Post(() => _ = VoiceTurnAsync(call, audio, interruption));
                }
                return true;
            }, call.Stop.Token);
        }
        catch (OperationCanceledException) when (call.Stop.IsCancellationRequested) { }
        catch (Exception) { if (!call.Stop.IsCancellationRequested) Notice(Get("Unable to record audio")); }
        finally
        {
            call.Stop.Cancel();
            call.Interrupt();
            _voiceCall = null;
            _runtime.SetVoiceCall(null);
            call.Stop.Dispose();
            UpdateCommands();
        }
    }

    private async Task VoiceTurnAsync(VoiceCall call, byte[] wave, bool interrupted)
    {
        if (_voiceCall != call) return;
        var token = call.Stop.Token;
        try
        {
            if (call.Muted || token.IsCancellationRequested) return;
            var transcript = (await WindowsVoiceAudio.RecognizeAsync(_runtime, call.Input, wave, token)).Trim();
            if (call.Muted || token.IsCancellationRequested || !EmptyComposer || _queued.Length > 0 ||
                !VoiceTurnDetector.IsSpeech(transcript)) return;
            var intent = interrupted ? VoiceTurnDetector.Classify(transcript) : VoiceInterruption.Send;
            if (intent == VoiceInterruption.Resume) return;
            call.Interrupt();
            if (intent == VoiceInterruption.Stop) return;
            if (ShouldStop)
            {
                await _runtime.Host.OpenConversation(_conversationId).StopAsync();
                if (token.IsCancellationRequested) return;
                await ReloadAsync();
            }
            if (token.IsCancellationRequested || call.Muted || !EmptyComposer || ShouldStop || _queued.Length > 0 ||
                _configuration == null || _composerSends.ContainsKey(_draftOwner)) return;
            DraftInput.Text = transcript;
            UpdateCommands();
            if (!SendButton.IsEnabled || ShouldStop) return;
            _runtime.SetVoiceCall(_conversationId, interrupted ? "interrupted" : null);
            call.Spoken.Clear();
            if (_graph != null)
                foreach (var row in DesktopRuntime.SelectedMessages(_graph)) call.Spoken[row.Id] = int.MaxValue;
            call.Reply = CancellationTokenSource.CreateLinkedTokenSource(token);
            call.Observing = call.Waiting = true;
            if (call.Preferences.ThinkingSound != "OFF")
            {
                call.Filler = CancellationTokenSource.CreateLinkedTokenSource(token);
                call.Playback = PlayVoiceFillerAsync(call, call.Playback, call.Filler.Token);
            }
            SendOrStop(this, new RoutedEventArgs());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to record audio")); }
        finally { call.Hold = false; call.Processing = false; }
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
            await WindowsVoiceAudio.PlayAsync(audio, token, () => call.Hold);
        }
        catch (Exception) { /* Optional filler must never interrupt the actual reply. */ }
        finally { call.Playing = false; }
    }

    private void ObserveVoiceReply()
    {
        if (_voiceCall is not { Reply: { } reply, Observing: true } call || _graph == null || reply.IsCancellationRequested) return;
        bool found = false;
        foreach (var row in DesktopRuntime.SelectedMessages(_graph))
        {
            if (row.Role != StoredMessageRole.Model) continue;
            int start = call.Spoken.GetValueOrDefault(row.Id);
            if (start == int.MaxValue) continue;
            found = true;
            var settled = row.Status is StoredMessageStatus.Success or StoredMessageStatus.Stopped or StoredMessageStatus.Error;
            if (row.Status is not (StoredMessageStatus.Error or StoredMessageStatus.Stopped))
            {
                var text = VoiceSpeechText.Clean(StringValue(row.Payload.Element, "text"), settled);
                foreach (var chunk in VoiceSpeechText.Chunks(text, ref start, settled, true))
                {
                    call.Waiting = false;
                    call.Filler?.Cancel();
                    call.Playback = PlayVoiceReplyAsync(call, call.Playback, chunk, reply.Token);
                }
                call.Spoken[row.Id] = start;
            }
            if (settled) call.Spoken[row.Id] = int.MaxValue;
        }
        if (found && _graph.Runs.All(run => !run.IsLive))
        {
            call.Waiting = false;
            call.Filler?.Cancel();
            call.Observing = false;
        }
    }

    private async Task PlayVoiceReplyAsync(VoiceCall call, Task previous, string plain, CancellationToken token)
    {
        call.Pending++;
        try
        {
            await previous;
            token.ThrowIfCancellationRequested();
            var audio = await WindowsVoiceAudio.SynthesizeAsync(_runtime, call.Output, plain, token);
            token.ThrowIfCancellationRequested();
            call.Playing = true;
            try { await WindowsVoiceAudio.PlayAsync(audio, token, () => call.Hold); }
            finally { call.Playing = false; }
        }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to play speech")); }
        finally { if (!token.IsCancellationRequested) call.Pending--; }
    }
}
