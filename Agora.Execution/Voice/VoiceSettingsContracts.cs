namespace Agora.Execution;

public interface IVoiceProfiles
{
    VoicePreferences ReadVoice(bool output);
    VoiceCallPreferences ReadVoiceCall();
    void SelectVoice(bool output, string id);
    void DeleteVoice(bool output, string id);
    SettingsDeletion PrepareDeletion(bool output, VoiceProfile expected);
    bool HasVoiceKey(bool output, VoiceProfile profile);
    string? GetProviderKey(string name);
    void SaveVoice(bool output, VoiceProfile profile, string? credential);
}

public interface ISpeechService
{
    Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null);
    IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token,
        string? previewKey = null);
}

public sealed partial class DesktopRuntime : IVoiceProfiles, ISpeechService { }
