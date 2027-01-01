using Agora.Providers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agora.Execution;

// Voice keys are scoped to one profile, direction, protocol and origin. Neither a portable
// profile nor changing its server can transfer a credential to the destination server.
public sealed record VoiceProfile(string Id, string Name, string Type, string Protocol = "openai",
    string PresetId = "", string BaseUrl = "", string Model = "", string Language = "", string Vocabulary = "",
    bool PreferOffline = false, string Voice = "", double Speed = 1)
{
    public bool Cloud => Type == "CLOUD";
    public string PrimaryLanguage => Language.Split('-', '_')[0].ToLowerInvariant();
    public int MaxSeconds => Protocol == "deepseek" ? 120 : 300;
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Name) || Type is not ("SYSTEM" or "CLOUD"))
            throw new ArgumentException("Invalid voice profile.");
        if (Cloud) VoiceTransport.Validate(this);
    }

    internal string Target(bool output)
    {
        var scope = JsonSerializer.Serialize(new[] { Id, Type, Protocol, BaseUrl.Trim().TrimEnd('/') });
        return "voice-" + (output ? "tts-" : "stt-") + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    internal JsonObject ToJson(bool output)
    {
        var item = new JsonObject
        {
            ["id"] = Id, ["name"] = Name, ["type"] = Type, ["protocol"] = Protocol, ["presetId"] = PresetId,
            ["baseUrl"] = BaseUrl.Trim().TrimEnd('/'), ["model"] = Model.Trim(), ["language"] = Language.Trim()
        };
        if (output) { item["voice"] = Voice.Trim(); item["speed"] = Math.Clamp(Speed, .5, 2); }
        else { item["vocabulary"] = Vocabulary; item["preferOffline"] = PreferOffline; }
        return item;
    }

    internal static VoiceProfile? From(JsonObject item)
    {
        string Get(string key) => item[key] is JsonValue node && node.TryGetValue<string>(out var text) ? text : "";
        if (Get("type") is not ("SYSTEM" or "CLOUD") || string.IsNullOrWhiteSpace(Get("id"))) return null;
        var url = Get("baseUrl").Trim().TrimEnd('/');
        if (Get("presetId") == "qwen" && url == "https://dashscope.aliyuncs.com/compatible-mode/v1")
            url = "https://dashscope-intl.aliyuncs.com/compatible-mode/v1";
        return new(Get("id"), Get("name"), Get("type"), Get("protocol") is "" ? "openai" : Get("protocol"),
            Get("presetId"), url, Get("model").Trim(), Get("language").Trim(), Get("vocabulary"),
            item["preferOffline"] is JsonValue offline && offline.TryGetValue<bool>(out var prefer) && prefer,
            Get("voice"), item["speed"] is JsonValue value && value.TryGetValue<double>(out var speed) ? Math.Clamp(speed, .5, 2) : 1);
    }
}

public sealed record VoicePreferences(bool Enabled, VoiceProfile[] Profiles, string ActiveId, string InputDevice, string OutputDevice = "auto")
{
    public VoiceProfile? Active => Profiles.FirstOrDefault(p => p.Id == ActiveId) ?? Profiles.FirstOrDefault();
    public bool Usable => Enabled && Active is not null;
}

public sealed record VoiceCallPreferences(bool BargeIn, string Sensitivity, string EndOfTurn, string ThinkingSound,
    int DelayMs, string Language)
{
    public int MarginDb => Sensitivity switch { "LOW" => 13, "HIGH" => 7, _ => 10 };
    public int SilenceMs => EndOfTurn switch { "FAST" => 1100, "PATIENT" => 2400, _ => 1600 };
}

internal sealed class VoiceProfiles : IVoiceProfiles, ISpeechService
{
    private readonly ProviderPublication state;
    private readonly IProviderCatalogReader connections;
    private readonly HttpClient http;
    // Voice and provider revisions are checked under the same publication gate
    // when copying a key. No credential service runs inside the gate.
    private readonly Dictionary<(bool Output, string Id), object> voiceVersions = new();

    internal VoiceProfiles(ProviderPublication state, IProviderCatalogReader connections, HttpClient http)
    {
        this.state = state;
        this.connections = connections;
        this.http = http;
    }

    private static string VoicePrefix(bool output) => output ? "textToSpeech" : "speechRecognition";
    private static VoicePreferences VoiceState(JsonObject root, bool output)
    {
        var prefix = VoicePrefix(output);
        var profiles = (root[prefix + "Configs"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(VoiceProfile.From).OfType<VoiceProfile>().DistinctBy(p => p.Id).ToArray();
        return new(root[prefix + "Enabled"]?.GetValue<bool>() == true, profiles,
            root[prefix + "ActiveId"]?.GetValue<string>() ?? "", root["speechRecognitionInputDevice"]?.GetValue<string>() ?? "auto",
            root["textToSpeechOutputDevice"]?.GetValue<string>() ?? "auto");
    }

    public VoicePreferences ReadVoice(bool output) => VoiceState(JsonNode.Parse(state.Settings.Read().Json)!.AsObject(), output);

    public VoiceCallPreferences ReadVoiceCall()
    {
        var root = JsonNode.Parse(state.Settings.Read().Json)!.AsObject();
        string Choice(string key, params string[] choices) => root["voiceCall" + key]?.GetValue<string>() is { } value &&
            choices.Contains(value) ? value : choices[0];
        return new(root["voiceCallBargeInEnabled"]?.GetValue<bool>() != false,
            Choice("BargeInSensitivity", "MEDIUM", "LOW", "HIGH"), Choice("EndOfTurnDelay", "BALANCED", "FAST", "PATIENT"),
            Choice("ThinkingSound", "SENTENCE", "CHIME", "OFF"), Math.Clamp(root["voiceCallThinkingSoundDelayMs"]?.GetValue<int>() ?? 1500, 200, 2000),
            Choice("ThinkingSoundLanguage", "AUTO", "CHINESE", "ENGLISH"));
    }

    public void SelectVoice(bool output, string id) => state.Settings.Update(root =>
    {
        if (VoiceState(root, output).Profiles.All(profile => profile.Id != id)) throw new InvalidOperationException("Voice profile is missing.");
        root[VoicePrefix(output) + "ActiveId"] = id;
    });

    public bool HasVoiceKey(bool output, VoiceProfile profile) =>
        profile.Cloud && !string.IsNullOrEmpty(state.Keys.ReadScoped(profile.Target(output)));

    public void SaveVoice(bool output, VoiceProfile profile, string? credential)
    {
        profile.Validate();
        ChangeVoice(output, profile.Id, profile, credential?.Trim());
    }

    public void DeleteVoice(bool output, string id) => ChangeVoice(output, id, null, null);

    public SettingsDeletion PrepareDeletion(bool output, VoiceProfile expected)
    {
        object? revision;
        lock (state.Gate) revision = voiceVersions.GetValueOrDefault((output, expected.Id));
        return new(() =>
        {
            ChangeVoice(output, expected.Id, null, null, expected, current: () =>
                revision == voiceVersions.GetValueOrDefault((output, expected.Id)));
            return Task.CompletedTask;
        });
    }

    private void ChangeVoice(bool output, string id, VoiceProfile? profile, string? credential, VoiceProfile? expected = null,
        bool create = false, Func<bool>? current = null, string? source = null)
    {
        VoiceProfile? old;
        object? revision;
        lock (state.Gate)
        {
            SettingsDeletion.Require(current?.Invoke() != false);
            old = ReadVoice(output).Profiles.FirstOrDefault(p => p.Id == id);
            revision = voiceVersions.GetValueOrDefault((output, id));
            if (expected != null) SettingsDeletion.Require(old == expected);
            if (create) SettingsDeletion.Require(old == null);
        }
        var previous = old?.Cloud == true ? old.Target(output) : null;
        var next = profile?.Cloud == true ? profile.Target(output) : null;
        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (next != null && (next != previous || credential != null))
            changes[next] = string.IsNullOrWhiteSpace(credential) ? null : credential;
        if (previous != null && previous != next) changes[previous] = null;

        state.Keys.CommitVoice(state.Settings, output, id, changes, root =>
        {
            // A platform key can be replaced independently of settings while
            // the destination is being written. Check it again outside the gate.
            if (source != null) SettingsDeletion.Require(state.Keys.Active(root, source)?.Trim() == credential);
            var settings = VoiceState(root, output);
            var items = settings.Profiles.ToList();
            int i = items.FindIndex(p => p.Id == id);
            SettingsDeletion.Require((i < 0 ? null : items[i]) == old);
            if (profile is null) { if (i >= 0) items.RemoveAt(i); }
            else if (i >= 0) items[i] = profile;
            else items.Add(profile);
            var prefix = VoicePrefix(output);
            var configs = root[prefix + "Configs"] as JsonArray ?? [];
            var existing = configs.OfType<JsonObject>().FirstOrDefault(item => VoiceProfile.From(item)?.Id == id);
            if (profile == null)
            {
                foreach (var item in configs.OfType<JsonObject>().Where(item => VoiceProfile.From(item)?.Id == id).ToArray())
                    configs.Remove(item);
            }
            else if (existing == null) configs.Add(profile.ToJson(output));
            else
                foreach (var (field, value) in profile.ToJson(output)) existing[field] = value?.DeepClone();
            if (root[prefix + "Configs"] != configs) root[prefix + "Configs"] = configs;
            if (items.All(p => p.Id != settings.ActiveId))
                root[prefix + "ActiveId"] = profile?.Id ?? items.FirstOrDefault()?.Id ?? "";
        }, () =>
        {
            if (profile == null) voiceVersions.Remove((output, id));
            else voiceVersions[(output, id)] = new();
        }, () => SettingsDeletion.Require(revision == voiceVersions.GetValueOrDefault((output, id)) &&
            current?.Invoke() != false));
    }

    public Task<string> TranscribeSpeechAsync(VoiceProfile profile, byte[] wav, CancellationToken token, string? previewKey = null) =>
        VoiceTransport.TranscribeAsync(http, profile, previewKey ?? state.Keys.ReadScoped(profile.Target(false)), wav, token);

    public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
        VoiceTransport.SynthesizeAsync(http, profile, previewKey ?? state.Keys.ReadScoped(profile.Target(true)), text, token);

    public IVoiceEdit BeginEdit(bool output, VoiceProfile original, bool create)
    {
        lock (state.Gate)
            return new VoiceProfileEdit(this, output, original, create, voiceVersions.GetValueOrDefault((output, original.Id)));
    }

    private sealed class VoiceProfileEdit(VoiceProfiles owner, bool output, VoiceProfile original,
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
            lock (owner.state.Gate)
            {
                if (finished || saving) return false;
                operation = ++selection;
                key = null;
                preset = null;
                if (!original.Cloud || chosen.Id != presetId || name == null ||
                    !Trusted(chosen, owner.connections.GetProvider(name)) || owner.state.Stopping) return false;
                connection = owner.state.Revision(name).Connection;
            }
            var secret = owner.state.GetProviderKey(name);
            lock (owner.state.Gate)
            {
                if (finished || saving || operation != selection || string.IsNullOrWhiteSpace(secret) ||
                    owner.state.Stopping ||
                    owner.state.Revision(name).Connection != connection ||
                    !Trusted(chosen, owner.connections.GetProvider(name))) return false;
                preset = chosen;
                key = secret;
                providerRevision = connection;
                return true;
            }
        }

        public bool CanReuse(VoiceProfile profile)
        {
            lock (owner.state.Gate)
                return !finished && profile.Cloud && profile.Id == original.Id && preset != null &&
                    profile.PresetId == preset.Id && profile.Protocol == preset.Protocol &&
                    profile.BaseUrl.Trim().TrimEnd('/') == preset.Url;
        }

        private bool Current(VoiceProfile profile) => CanReuse(profile) && preset?.Provider is { } name &&
            owner.state.Revision(name).Connection == providerRevision &&
            Trusted(preset, owner.connections.GetProvider(name));

        private string? Resolve(VoiceProfile profile)
        {
            string name;
            long operation;
            lock (owner.state.Gate)
            {
                if (!Current(profile) || owner.state.Stopping) return null;
                name = preset!.Provider!;
                operation = selection;
            }
            var secret = owner.state.GetProviderKey(name);
            lock (owner.state.Gate)
                return operation == selection && !owner.state.Stopping &&
                    Current(profile) && secret == key ? key : null;
        }

        public bool TrySave(VoiceProfile profile, string? credential, bool reuse)
        {
            string? source;
            lock (owner.state.Gate)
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
                owner.ChangeVoice(output, original.Id, profile, credential?.Trim(), create ? null : original, create,
                    () => !finished && revision == owner.voiceVersions.GetValueOrDefault((output, original.Id)) &&
                        (!reuse || Current(profile)), source);
                Dispose();
                return true;
            }
            catch (SettingsDeletion.Changed) { return false; }
            finally { lock (owner.state.Gate) saving = false; }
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
            owner.TranscribeSpeechAsync(profile, wav, token, PreviewKey(false, profile, previewKey, token));

        public IAsyncEnumerable<byte[]> SynthesizeSpeechAsync(VoiceProfile profile, string text, CancellationToken token, string? previewKey = null) =>
            owner.SynthesizeSpeechAsync(profile, text, token, PreviewKey(true, profile, previewKey, token));

        public void Dispose()
        {
            lock (owner.state.Gate)
            {
                finished = true;
                key = null;
                preset = null;
            }
        }
    }
}
