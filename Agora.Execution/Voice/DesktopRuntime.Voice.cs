using Agora.Providers;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    private volatile Tuple<string, string?>? voiceCall;

    public bool IsVoiceCall(string conversationId) => voiceCall?.Item1 == conversationId;

    // Completion can wait on both the UI dispatcher and a storage lookup.
    public bool ShouldNotifyCompletion(string id, bool task, bool completed, bool inCallAtCompletion) =>
        !inCallAtCompletion && !IsVoiceCall(id) && (task ? NotifyTasks : completed && NotifyReplies);

    public void SetVoiceCall(string? conversationId, string? cut = null) =>
        voiceCall = conversationId is null ? null : Tuple.Create(conversationId, cut);

    private async ValueTask<CompiledPrompt> ResolveVoicePromptAsync(OpenAiChatConfiguration config, string? conversationId,
        CancellationToken token, string? promptId)
    {
        var prompt = await ResolveConversationPromptAsync(config, conversationId, token, promptId).ConfigureAwait(false);
        if (voiceCall is not { } call || conversationId != call.Item1) return prompt;
        const string note = "You are in a live voice call with the user. Reply concisely in natural spoken language, " +
            "avoiding Markdown tables, bullet lists, and long code blocks unless specifically requested.";
        var cut = call.Item2 is { Length: > 0 } ? "\n[Your previous spoken reply was interrupted. Continue naturally without repeating already-spoken content.]" : "";
        return prompt with { System = string.IsNullOrWhiteSpace(prompt.System) ? note + cut : prompt.System + "\n\n" + note + cut };
    }

    public VoicePreferences ReadVoice(bool output) => voiceProfiles.ReadVoice(output);
    public VoiceCallPreferences ReadVoiceCall() => voiceProfiles.ReadVoiceCall();
    public void SelectVoice(bool output, string id) => voiceProfiles.SelectVoice(output, id);
    public bool HasVoiceKey(bool output, VoiceProfile profile) => voiceProfiles.HasVoiceKey(output, profile);
    public void SaveVoice(bool output, VoiceProfile profile, string? credential) => voiceProfiles.SaveVoice(output, profile, credential);
    public void DeleteVoice(bool output, string id) => voiceProfiles.DeleteVoice(output, id);
    SettingsDeletion IVoiceProfiles.PrepareDeletion(bool output, VoiceProfile expected) => voiceProfiles.PrepareDeletion(output, expected);
    IVoiceEdit IVoiceProfiles.BeginEdit(bool output, VoiceProfile original, bool create) =>
        voiceProfiles.BeginEdit(output, original, create);
    public Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null) =>
        voiceProfiles.TranscribeSpeechAsync(profile, wav, token, previewKey);
    public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
        voiceProfiles.SynthesizeSpeechAsync(profile, text, token, previewKey);
}
