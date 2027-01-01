using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

// The snapshot is valid on the UI thread only. Take a fresh one after every
// suspend point. Device drivers receive only their lease token.
internal readonly record struct VoiceEditorState(ComposerSession Editor, string? Model, bool Queued, bool TextEmpty)
{
    internal bool Empty => TextEmpty && Editor.Draft.Attachments.Count == 0;

    internal VoiceDraft? Snapshot() => TextEmpty && !Queued
        ? new(Editor, Editor.Draft.Attachments.ToArray(), Editor.NewChat ? Editor.Policy.Choice(Editor.Draft) : "", Model)
        : null;

    internal bool Matches(VoiceDraft draft) =>
        Editor == draft.Editor && draft.Editor.Current && Model == draft.Model && !Queued && TextEmpty &&
        (!Editor.NewChat || Editor.Policy.Choice(Editor.Draft) == draft.Pair) &&
        DraftAttachment.MatchesSelection(draft.Attachments, draft.Editor.Draft.Attachments);
}

internal readonly record struct VoicePage(VoiceEditorState Draft, string Conversation, string? LiveRun,
    bool Locked, bool Transitioning, bool Configured, bool Closing, bool Closed)
{
    internal bool Unavailable => Closing || Closed;
    internal bool CanConnect => !Unavailable && Draft.Empty && LiveRun == null && !Draft.Queued && Configured;
    internal bool CanSubmit => !Locked && LiveRun == null;
    internal VoiceDraft? Snapshot() => Locked ? null : Draft.Snapshot();
    internal bool Matches(VoiceDraft draft) => !Unavailable && !Transitioning && Configured && Draft.Matches(draft);
}

internal sealed class VoiceConversation(
    Func<VoicePage> page, Func<VoiceFillerAudio> filler, Action<string?, string?> setVoiceCall,
    Action<string> clearAlert, Func<string, string, Task> stop, Func<Task> reload,
    Func<SpokenSubmission?, VoiceSendDraft?, Task> submit)
{
    internal event Action? Changed;
    internal event Action<string>? Notice;
    internal VoiceCall? Call { get; private set; }

    internal void ClearSuppression() => setVoiceCall(null, null);

    internal void Dictate(VoiceSendDraft draft, bool sendEnabled)
    {
        var current = page();
        if (!current.Unavailable && draft.Model == current.Draft.Model && sendEnabled &&
            !(current.Draft.Empty && current.LiveRun != null))
            _ = submit(null, draft);
    }

    internal async Task StartAsync(VoiceDeviceSession devices, CallAudio.Spectrum spectrum,
        IVoiceProfiles profiles, ISpeechService speech)
    {
        var initial = page();
        if (initial.Locked || !initial.CanConnect || devices.TryBegin(VoiceDeviceSession.Mode.Call) is not { } lease) return;
        var token = lease.Token;
        try
        {
            Changed?.Invoke();
            await lease.Ready.WaitAsync(token);
            var (stt, tts, preferences) = await Task.Run(() =>
                (profiles.ReadVoice(false), profiles.ReadVoice(true), profiles.ReadVoiceCall()), token);
            if (!lease.Current || !initial.Draft.Editor.Current || !page().CanConnect ||
                stt is not { Enabled: true, Active: { } input } || tts is not { Enabled: true, Active: { } output }) return;
            var call = Call = new VoiceCall(input, output, preferences, speech, filler(), spectrum, token);
            call.Changed += () => Changed?.Invoke();
            call.Notice += text => Notice?.Invoke(text);
            call.SpeechStarted += () => call.Draft = page().Snapshot();
            call.Transcript += (draft, text, interrupted, ct) => _ = VoiceTurnAsync(call, draft, text, interrupted, ct);
            var id = page().Conversation;
            setVoiceCall(id, null);
            clearAlert(id);
            await call.CaptureAsync(DesktopPlatform.Current.Audio, stt.InputDevice, tts.OutputDevice);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (lease.Current && !page().Closed) Notice?.Invoke(UiText.Get("Unable to record audio")); }
        finally
        {
            Call = null;
            lease.Dispose();
            setVoiceCall(null, null);
            if (!page().Unavailable) Changed?.Invoke();
        }
    }

    private bool VoiceDraftMatches(VoiceCall call, VoiceDraft draft, CancellationToken token) =>
        !token.IsCancellationRequested && Call == call && !call.Muted && page().Matches(draft);

    internal bool Matches(SpokenSubmission spoken, FrozenComposerInput frozen) =>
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
            if (page().LiveRun is { } live)
            {
                await stop(page().Conversation, live);
                if (!VoiceDraftMatches(call, draft, token)) return;
                await reload();
            }
            if (!VoiceDraftMatches(call, draft, token) || !page().CanSubmit) return;
            byte[]? jpeg = await call.Vision.SnapshotAsync(token);
            if (!VoiceDraftMatches(call, draft, token) || !page().CanSubmit) return;
            setVoiceCall(page().Conversation, interrupted ? "interrupted" : null);
            await submit(new SpokenSubmission(call, draft, new VoiceTurnInput(transcript, jpeg), token), null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) Notice?.Invoke(UiText.Get("Unable to record audio")); }
    }
}
