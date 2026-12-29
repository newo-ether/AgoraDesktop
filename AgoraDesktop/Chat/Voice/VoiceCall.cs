using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Agora.Storage;

namespace AgoraDesktop;

internal sealed record VoiceDraft(ComposerSession Editor, DraftAttachment[] Attachments, string Pair, string? Model);
internal sealed record SpokenSubmission(VoiceCall Call, VoiceDraft Draft, VoiceTurnInput Input, CancellationToken Token);

internal sealed class VoiceCall(VoiceProfile input, VoiceProfile output, VoiceCallPreferences preferences)
{
    public VoiceProfile Input => input;
    public VoiceProfile Output => output;
    public VoiceCallPreferences Preferences => preferences;
    public readonly VoiceVisionSession Vision = new();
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
    public CancellationTokenSource? Reply { get; private set; }
    public CancellationTokenSource? Filler { get; private set; }

    public CancellationToken StartReply()
    {
        Interrupt();
        Reply = CancellationTokenSource.CreateLinkedTokenSource(Stop.Token);
        return Reply.Token;
    }

    public CancellationToken StartFiller(CancellationToken token)
    {
        Filler = CancellationTokenSource.CreateLinkedTokenSource(token);
        return Filler.Token;
    }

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
