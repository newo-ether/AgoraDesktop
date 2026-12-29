using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

public partial class MainWindow
{
    private VoiceCall? _voiceCall;

    private async Task RunVoiceCallAsync()
    {
        if (_windowClosed || _closingRuntime || ComposerLocked || !ComposerHost.Empty ||
            _graph?.Runs.Any(r => r.IsLive) == true || QueueHost.HasItems || _configuration == null ||
            _voiceDevices.TryBegin(VoiceDeviceSession.Mode.Call) is not { } lease) return;
        var editor = ComposerHost.Session;
        var token = lease.Token;
        try
        {
            UpdateCommands();
            await lease.Ready.WaitAsync(token);
            var (stt, tts, preferences) = await Task.Run(() =>
                (_runtime.ReadVoice(false), _runtime.ReadVoice(true), _runtime.ReadVoiceCall()), token);
            if (!lease.Current || !editor.Current || _windowClosed || _closingRuntime || !ComposerHost.Empty ||
                _configuration == null || _graph?.Runs.Any(r => r.IsLive) == true || QueueHost.HasItems ||
                stt is not { Enabled: true, Active: { } input } || tts is not { Enabled: true, Active: { } output }) return;
            var call = _voiceCall = new VoiceCall(input, output, preferences, _runtime, FillerAudio, CallBar.Spectrum, token);
            call.Changed += UpdateCommands;
            call.Notice += Notice;
            call.SpeechStarted += () => call.Draft = SnapshotVoiceDraft();
            call.Transcript += (draft, text, interrupted, ct) => _ = VoiceTurnAsync(call, draft, text, interrupted, ct);
            _runtime.SetVoiceCall(_conversationId);
            _notifications?.Clear(_conversationId);
            await call.CaptureAsync(DesktopPlatform.Current.Audio, stt.InputDevice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (lease.Current && !_windowClosed) Notice(Get("Unable to record audio")); }
        finally
        {
            _voiceCall = null;
            lease.Dispose();
            _runtime.SetVoiceCall(null);
            if (!_windowClosed && !_closingRuntime) UpdateCommands();
        }
    }

    private VoiceDraft? SnapshotVoiceDraft() =>
        string.IsNullOrWhiteSpace(DraftInput.Text) && !ComposerLocked && !QueueHost.HasItems
            ? new(ComposerHost.Session, ComposerHost.Session.Draft.Attachments.ToArray(),
                ComposerHost.Session.Owner == "new-chat" ? ComposerHost.Session.Policy.Choice(ComposerHost.Session.Draft) : "", _presentedModel)
            : null;

    private bool VoiceDraftMatches(VoiceCall call, VoiceDraft draft, CancellationToken token) =>
        !token.IsCancellationRequested && _voiceCall == call && !call.Muted && !_windowClosed && !_closingRuntime &&
        ComposerHost.Session == draft.Editor && draft.Editor.Current && _presentedModel == draft.Model &&
        !ConversationSwitching && !_selectingModel && !_loadingConversation && _configuration != null &&
        !QueueHost.HasItems && string.IsNullOrWhiteSpace(DraftInput.Text) &&
        (ComposerHost.Session.Owner != "new-chat" || ComposerHost.Session.Policy.Choice(ComposerHost.Session.Draft) == draft.Pair) &&
        DraftAttachment.MatchesSelection(draft.Attachments, draft.Editor.Draft.Attachments);

    private bool VoiceDraftMatches(SpokenSubmission spoken, FrozenComposerInput frozen) =>
        VoiceDraftMatches(spoken.Call, spoken.Draft, spoken.Token) && string.IsNullOrWhiteSpace(frozen.Text) &&
        DraftAttachment.MatchesSelection(spoken.Draft.Attachments, frozen.Attachments) &&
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
            if (_graph?.Runs.FirstOrDefault(r => r.IsLive) is { } live)
            {
                await QueueHost.Observe(_runtime, _conversationId).StopAsync(live.Id);
                if (!VoiceDraftMatches(call, draft, token)) return;
                await ReloadAsync();
            }
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            byte[]? jpeg = await call.Vision.SnapshotAsync(token);
            if (!VoiceDraftMatches(call, draft, token) || ComposerLocked || _graph?.Runs.Any(r => r.IsLive) == true) return;
            _runtime.SetVoiceCall(_conversationId, interrupted ? "interrupted" : null);
            await SubmitComposerAsync(new SpokenSubmission(call, draft, new VoiceTurnInput(transcript, jpeg), token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Notice(Get("Unable to record audio")); }
    }
}
