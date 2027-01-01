namespace Agora.Storage;

public sealed class VoiceControlPreferences
{
    internal VoiceControlPreferences(DesktopSettingsStore store)
    {
        SettingValue<string> Choice(string key, string fallback, params string[] choices) =>
            new(store, key, fallback, value => choices.Contains(value) ? value : fallback);
        Recognition = new(store, "speechRecognitionEnabled", false);
        Synthesis = new(store, "textToSpeechEnabled", false);
        OutputDevice = new(store, "textToSpeechOutputDevice", "auto");
        InputDevice = new(store, "speechRecognitionInputDevice", "auto");
        BargeIn = new(store, "voiceCallBargeInEnabled", true);
        Sensitivity = Choice("voiceCallBargeInSensitivity", "MEDIUM", "LOW", "HIGH");
        EndOfTurn = Choice("voiceCallEndOfTurnDelay", "BALANCED", "FAST", "PATIENT");
        ThinkingSound = Choice("voiceCallThinkingSound", "SENTENCE", "CHIME", "OFF");
        DelayMs = new(store, "voiceCallThinkingSoundDelayMs", 1500, value => Math.Clamp(value, 200, 2000));
        Language = Choice("voiceCallThinkingSoundLanguage", "AUTO", "CHINESE", "ENGLISH");
    }

    public SettingToggle Recognition { get; }
    public SettingToggle Synthesis { get; }
    public SettingValue<string> OutputDevice { get; }
    public SettingValue<string> InputDevice { get; }
    public SettingToggle BargeIn { get; }
    public SettingValue<string> Sensitivity { get; }
    public SettingValue<string> EndOfTurn { get; }
    public SettingValue<string> ThinkingSound { get; }
    public SettingValue<int> DelayMs { get; }
    public SettingValue<string> Language { get; }
}
