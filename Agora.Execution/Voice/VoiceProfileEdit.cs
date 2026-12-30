using Agora.Providers;

namespace Agora.Execution;

public sealed partial class DesktopRuntime
{
    IVoiceEdit IVoiceProfiles.BeginEdit(bool output, VoiceProfile original, bool create)
    {
        lock (automationGate)
            return new VoiceProfileEdit(this, output, original, create, voiceVersions.GetValueOrDefault((output, original.Id)));
    }

    private sealed class VoiceProfileEdit(DesktopRuntime runtime, bool output, VoiceProfile original,
        bool create, object? revision) : IVoiceEdit
    {
        private VoicePreset? preset;
        private string? key;
        private long providerRevision;
        private long selection;
        private bool finished, saving;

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
            var chosen = VoicePreset.Lookup(output, presetId);
            var name = chosen.Provider;
            long operation, connection;
            lock (runtime.automationGate)
            {
                if (finished || saving) return false;
                operation = ++selection;
                key = null;
                preset = null;
                if (!original.Cloud || chosen.Id != presetId || name == null ||
                    !Trusted(chosen, runtime.GetProvider(name)) || Volatile.Read(ref runtime.exiting) != 0) return false;
                connection = runtime.providerRevisions.GetValueOrDefault(name).Connection;
            }
            var secret = runtime.GetProviderKey(name);
            lock (runtime.automationGate)
            {
                if (finished || saving || operation != selection || string.IsNullOrWhiteSpace(secret) ||
                    Volatile.Read(ref runtime.exiting) != 0 ||
                    runtime.providerRevisions.GetValueOrDefault(name).Connection != connection ||
                    !Trusted(chosen, runtime.GetProvider(name))) return false;
                preset = chosen;
                key = secret;
                providerRevision = connection;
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

        private bool Current(VoiceProfile profile) => CanReuse(profile) && preset?.Provider is { } name &&
            runtime.providerRevisions.GetValueOrDefault(name).Connection == providerRevision &&
            Trusted(preset, runtime.GetProvider(name));

        private string? Resolve(VoiceProfile profile)
        {
            string name;
            long operation;
            lock (runtime.automationGate)
            {
                if (!Current(profile) || Volatile.Read(ref runtime.exiting) != 0) return null;
                name = preset!.Provider!;
                operation = selection;
            }
            var secret = runtime.GetProviderKey(name);
            lock (runtime.automationGate)
                return operation == selection && Volatile.Read(ref runtime.exiting) == 0 &&
                    Current(profile) && secret == key ? key : null;
        }

        public bool TrySave(VoiceProfile profile, string? credential, bool reuse)
        {
            string? source;
            lock (runtime.automationGate)
            {
                if (finished || saving || profile.Id != original.Id || profile.Type != original.Type)
                    return false;
                source = reuse ? preset?.Provider : null;
                saving = true;
            }
            try
            {
                if (reuse && (credential != null || (credential = Resolve(profile)) == null)) return false;
                profile.Validate();
                runtime.ChangeVoice(output, original.Id, profile, credential?.Trim(), create ? null : original, create,
                    () => !finished && revision == runtime.voiceVersions.GetValueOrDefault((output, original.Id)) &&
                        (!reuse || Current(profile)), source);
                Dispose();
                return true;
            }
            catch (SettingsDeletion.Changed) { return false; }
            finally { lock (runtime.automationGate) saving = false; }
        }

        private string PreviewKey(bool synthesis, VoiceProfile profile, string? supplied, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (synthesis != output || supplied != null || Resolve(profile) is not { } secret)
                throw new InvalidOperationException("Invalid voice profile.");
            token.ThrowIfCancellationRequested();
            return secret;
        }

        public Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null) =>
            runtime.TranscribeSpeechAsync(profile, wav, token, PreviewKey(false, profile, previewKey, token));

        public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
            runtime.SynthesizeSpeechAsync(profile, text, token, PreviewKey(true, profile, previewKey, token));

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
