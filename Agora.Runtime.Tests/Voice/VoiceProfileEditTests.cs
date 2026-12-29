using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class VoiceProfileEditTests
{
    private static readonly VoiceProfile Profile = new("voice", "Speech", "CLOUD", "openai", "openai",
        "https://api.openai.com/v1", "whisper-1");

    [Fact]
    public async Task ReuseIsRestrictedToTheChosenPresetOriginDirectionAndProviderRevision()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.SetProviderKey("OpenAI", "synthetic");
        IVoiceProfiles profiles = runtime;
        using var edit = profiles.BeginEdit(false, Profile, true);
        Assert.False(edit.SelectSavedKey("custom"));
        Assert.True(edit.SelectSavedKey("openai"));
        Assert.True(edit.CanReuse(Profile));
        foreach (var other in new[]
        {
            Profile with { Id = "other" }, Profile with { PresetId = "custom" },
            Profile with { Protocol = "gemini" }, Profile with { BaseUrl = "https://other.invalid" },
            Profile with { BaseUrl = Profile.BaseUrl + "/different" }
        })
        {
            Assert.False(edit.CanReuse(other));
            Assert.False(edit.TrySave(other, null, true));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                edit.TranscribeSpeechAsync(other, [], TestContext.Current.CancellationToken));
        }
        Assert.Throws<InvalidOperationException>(() =>
            edit.SynthesizeSpeechAsync(Profile, "sample", TestContext.Current.CancellationToken));
        runtime.SetProviderKey("OpenAI", "replacement");
        runtime.SetProviderKey("OpenAI", "synthetic");
        Assert.False(edit.TrySave(Profile, null, true));
        Assert.Empty(runtime.ReadVoice(false).Profiles);
        Assert.True(edit.SelectSavedKey("openai"));
        Assert.True(edit.TrySave(Profile, null, true));
        Assert.False(edit.TrySave(Profile, null, true));
        Assert.True(runtime.HasVoiceKey(false, Profile));
        Assert.False(runtime.HasVoiceKey(true, Profile));
        Assert.DoesNotContain("synthetic", runtime.Settings.Read().Json);
    }

    [Fact]
    public async Task AProviderNameAloneCannotGrantVoiceKeyAccess()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var source = new DesktopProviderInfo("SiliconFlow", ProviderProtocol.OpenAiChat, "https://other.invalid", false, []);
        runtime.SaveProvider(source);
        runtime.SetProviderKey(source.Name, "synthetic");
        using var edit = ((IVoiceProfiles)runtime).BeginEdit(false, Profile, true);
        Assert.False(edit.SelectSavedKey("siliconflow"));
        var preset = VoicePreset.Lookup(false, "siliconflow");
        runtime.SaveProvider(source with { BaseUrl = preset.Url });
        Assert.True(edit.SelectSavedKey(preset.Id));
        runtime.SaveProvider(source);
        Assert.False(edit.TrySave(Profile with { PresetId = preset.Id, BaseUrl = preset.Url }, null, true));
        Assert.False(runtime.HasVoiceKey(false, Profile));
    }

    [Fact]
    public async Task SameIdRecreationAndConcurrentProfileEditsInvalidateStaleSaves()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        IVoiceProfiles voices = runtime;
        using var create = voices.BeginEdit(false, Profile, true);
        runtime.SaveVoice(false, Profile, "original");
        Assert.False(create.TrySave(Profile, "wrong", false));
        using var previous = voices.BeginEdit(false, Profile, false);
        runtime.DeleteVoice(false, Profile.Id);
        runtime.SaveVoice(false, Profile, "new");
        Assert.False(previous.TrySave(Profile with { Name = "obsolete" }, "wrong", false));
        runtime.Settings.Update(root =>
        {
            var profiles = root["speechRecognitionConfigs"]!.AsArray();
            profiles[0]!["future"] = "保留";
            profiles.Add(new JsonObject { ["type"] = "future", ["id"] = "untouched" });
        });
        using var first = voices.BeginEdit(false, Profile, false);
        using var second = voices.BeginEdit(false, Profile, false);
        var token = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(Task.Run(() => first.TrySave(Profile with { Name = "first" }, null, false), token),
            Task.Run(() => second.TrySave(Profile with { Name = "second" }, null, false), token));
        Assert.Single(results, saved => saved);
        Assert.Equal(results[0] ? "first" : "second", runtime.ReadVoice(false).Active!.Name);
        var configs = runtime.Settings.Read().Element.GetProperty("speechRecognitionConfigs");
        Assert.Equal("保留", configs[0].GetProperty("future").GetString());
        Assert.Equal("untouched", configs[1].GetProperty("id").GetString());
        Assert.True(runtime.HasVoiceKey(false, Profile));
    }

    [Fact]
    public async Task VoicePreferenceDefaultsAndChoiceFallbacksMatchTheCallRuntime()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        var controls = runtime.Settings.Voice;
        runtime.Settings.Update(root =>
        {
            root["voiceCallThinkingSoundDelayMs"] = 7000;
            root["voiceCallBargeInSensitivity"] = "UNKNOWN";
        });
        var call = runtime.ReadVoiceCall();
        Assert.Equal(call.Sensitivity, controls.Sensitivity.Read());
        Assert.Equal(call.DelayMs, controls.DelayMs.Read());
        Assert.True(controls.Sensitivity.TrySet(call.Sensitivity, "LOW"));
        Assert.True(controls.BargeIn.TryChange(controls.BargeIn.Read()));
        Assert.True(controls.DelayMs.TrySet(2000, 800));
        Assert.False(controls.DelayMs.TrySet(2000, 700));
        Assert.Equal(call with { BargeIn = false, Sensitivity = "LOW", DelayMs = 800 }, runtime.ReadVoiceCall());
        Assert.False(controls.Synthesis.Enabled);
        Assert.True(controls.Recognition.TryChange(controls.Recognition.Read()));
        Assert.True(runtime.ReadVoice(false).Enabled);
        Assert.False(runtime.ReadVoice(true).Enabled);
    }
}
