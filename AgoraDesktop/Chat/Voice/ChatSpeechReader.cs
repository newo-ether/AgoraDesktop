using System;
using System.Threading;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia.Threading;
using static AgoraDesktop.UiText;

namespace AgoraDesktop;

internal sealed class ChatSpeechReader(IVoiceProfiles profiles, ISpeechService speech, VoiceDeviceSession devices)
{
    private VoiceDeviceSession.Lease? active;
    public string? MessageId { get; private set; }
    public bool Loading { get; private set; }
    public event Action<string>? Changed;
    public event Action<string>? Notice;

    public async Task ToggleAsync(string id, string text)
    {
        if (MessageId == id && active?.Current == true)
        {
            devices.Stop();
            return;
        }
        if (devices.TryBegin(VoiceDeviceSession.Mode.Reading) is not { } lease) return;
        var previous = MessageId;
        active = lease;
        MessageId = id;
        Loading = true;
        var token = lease.Token;
        try
        {
            if (previous != null) Changed?.Invoke(previous);
            Changed?.Invoke(id);
            await lease.Ready.WaitAsync(token);
            await Task.Run(async () =>
            {
                if (profiles.ReadVoice(true) is not { Enabled: true, Active: { } profile, OutputDevice: var device }) return;
                var plain = VoiceSpeechText.Clean(text);
                token.ThrowIfCancellationRequested();
                if (!VoiceSpeechText.HasSpeech(plain))
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (lease.Current) Notice?.Invoke(Get("Nothing to read aloud"));
                    });
                    return;
                }
                int cursor = 0;
                bool first = true;
                foreach (var sentence in VoiceSpeechText.Chunks(plain, ref cursor, true, false))
                {
                    token.ThrowIfCancellationRequested();
                    await CallAudio.SpeakAsync(speech, profile, sentence, Task.CompletedTask, () =>
                    {
                        if (!first) return;
                        first = false;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!lease.Current) return;
                            Loading = false;
                            Changed?.Invoke(id);
                        });
                    }, null, null, token, () => device);
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (lease.Current) Notice?.Invoke(Get("Unable to play speech")); }
        finally
        {
            lease.Dispose();
            if (active == lease)
            {
                active = null;
                MessageId = null;
                Loading = false;
                Changed?.Invoke(id);
            }
        }
    }
}
