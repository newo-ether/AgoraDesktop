namespace Agora.Execution;

public interface IVoiceProfiles
{
    VoicePreferences ReadVoice(bool output);
    VoiceCallPreferences ReadVoiceCall();
    void SelectVoice(bool output, string id);
    SettingsDeletion PrepareDeletion(bool output, VoiceProfile expected);
    bool HasVoiceKey(bool output, VoiceProfile profile);
    IVoiceEdit BeginEdit(bool output, VoiceProfile original, bool create);
}

// Provider keys never leave execution. Only previews and saves of the
// original voice in the requested direction may use a selected preset.
public interface IVoiceEdit : ISpeechService, IDisposable
{
    bool SelectSavedKey(string presetId);
    bool CanReuse(VoiceProfile profile);
    bool TrySave(VoiceProfile profile, string? credential, bool reuse);
}

public interface ISpeechService
{
    Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null);
    IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token,
        string? previewKey = null);
}

public sealed partial class DesktopRuntime : IVoiceProfiles, ISpeechService { }
