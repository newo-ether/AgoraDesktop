using Agora.Providers;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    IVoiceEdit IVoiceProfiles.BeginEdit(bool output, VoiceProfile original, bool create)
    {
        lock (voiceGate)
            return new VoiceProfileEdit(this, output, original, create, voiceGate.Revision((output, original.Id)));
    }

    private sealed class VoiceProfileEdit(DesktopRuntime runtime, bool output, VoiceProfile original,
        bool create, object? revision) : IVoiceEdit
    {
        private VoicePreset? preset;
        private string? key;
        private long providerRevision;
        private bool finished;

        private static bool Trusted(VoicePreset preset, DesktopProviderInfo? source)
        {
            if (source == null || source.Name != preset.Provider) return false;
            var known = DesktopProviderCatalog.ConfigurableBuiltIns.FirstOrDefault(item => item.Name == source.Name);
            // Qwen and DeepSeek have separate chat and voice paths. Both
            // must match their own catalog entry. Other presets without a
            // built-in chat provider require the exact official API root.
            var address = source.BaseUrl.Trim().TrimEnd('/');
            if (known.Name == null) return address == preset.Url &&
                source.Protocol is ProviderProtocol.OpenAiChat or ProviderProtocol.OpenAiResponses;
            return source.BuiltIn && address == known.BaseUrl &&
                (source.Protocol == known.Protocol || source.Name == "OpenAI" && source.Protocol == ProviderProtocol.OpenAiResponses);
        }

        public bool SelectSavedKey(string presetId)
        {
            lock (runtime.automationGate)
            {
                key = null;
                preset = null;
                var chosen = VoicePreset.Lookup(output, presetId);
                if (finished || !original.Cloud || chosen.Id != presetId || chosen.Provider is not { } name ||
                    !Trusted(chosen, runtime.GetProvider(name))) return false;
                var secret = runtime.GetProviderKey(name);
                if (string.IsNullOrWhiteSpace(secret)) return false;
                preset = chosen;
                key = secret;
                providerRevision = runtime.providerRevisions.GetValueOrDefault(name).Connection;
                return true;
            }
        }

        public bool CanReuse(VoiceProfile profile)
        {
            lock (runtime.automationGate)
                return !finished && profile.Cloud && profile.Id == original.Id && preset != null &&
                    profile.PresetId == preset.Id && profile.Protocol == preset.Protocol &&
                    profile.BaseUrl.Trim().TrimEnd('/') == preset.Url;
        }

        private string? Resolve(VoiceProfile profile)
        {
            if (!CanReuse(profile) || preset?.Provider is not { } name ||
                runtime.providerRevisions.GetValueOrDefault(name).Connection != providerRevision ||
                !Trusted(preset, runtime.GetProvider(name)) || runtime.GetProviderKey(name) != key) return null;
            return key;
        }

        public bool TrySave(VoiceProfile profile, string? credential, bool reuse)
        {
            lock (runtime.automationGate)
            {
                if (finished || profile.Id != original.Id || profile.Type != original.Type)
                    return false;
                if (reuse && (credential != null || (credential = Resolve(profile)) == null)) return false;
                profile.Validate();
                lock (runtime.voiceGate)
                {
                    if (revision != runtime.voiceGate.Revision((output, original.Id))) return false;
                    try { runtime.ChangeVoice(output, original.Id, profile, credential?.Trim(), create ? null : original, create); }
                    catch (SettingsDeletion.Changed) { return false; }
                }
                Dispose();
                return true;
            }
        }

        private string PreviewKey(bool synthesis, VoiceProfile profile, string? supplied)
        {
            lock (runtime.automationGate)
            {
                if (synthesis != output || supplied != null || Resolve(profile) is not { } secret)
                    throw new InvalidOperationException("Invalid voice profile.");
                return secret;
            }
        }

        public Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null) =>
            runtime.TranscribeSpeechAsync(profile, wav, token, PreviewKey(false, profile, previewKey));

        public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
            runtime.SynthesizeSpeechAsync(profile, text, token, PreviewKey(true, profile, previewKey));

        public void Dispose()
        {
            lock (runtime.automationGate)
            {
                finished = true;
                key = null;
                preset = null;
            }
        }
    }
}
