using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderConsumerIsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DesktopModelReference Model = new("OpenAI", "m");
    private static readonly VoiceProfile Profile = new("speech", "Speech", "CLOUD", "openai",
        "openai", "https://api.openai.com/v1", "whisper-1");

    private static void Select(DesktopRuntime runtime)
    {
        runtime.SetProviderKey(Model.Provider, "original");
        runtime.SetFetchedModels(Model.Provider, [Model.Model]);
        runtime.SetEnabledModels([Model]);
        runtime.SelectProviderModel(Model);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("transcription")]
    [InlineData("select")]
    [InlineData("preview")]
    [InlineData("save")]
    [InlineData("write")]
    public async Task DelayedConsumerCannotBlockRevocationOrUseTheOldKey(string operation)
    {
        using var vault = new PausedVault();
        using var wire = new Offline();
        using var http = new HttpClient(wire);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http, providerVault: vault);
        Select(runtime);
        var configuration = runtime.ReadChatModels(Model.Prefixed).Configuration!;
        runtime.Settings.Update(root =>
        {
            root["imageGenEnabled"] = operation == "generation";
            root["imageGenModel"] = Model.Prefixed;
            root["imageTranscriptionEnabled"] = operation == "transcription";
            root["imageTranscriptionEnabledModels"] = new JsonArray(Model.Prefixed);
            root["imageTranscriptionModel"] = Model.Prefixed;
        });
        var tools = runtime.BuildTools("chat", configuration, false);
        using var edit = ((IVoiceProfiles)runtime).BeginEdit(false, Profile, true);
        if (operation != "select") Assert.True(edit.SelectSavedKey("openai"));
        vault.Pause(operation == "write" ? Profile.Target(false) : PausedVault.ProviderTarget);
        var consumer = Task.Run(async () =>
        {
            switch (operation)
            {
                case "generation":
                    var result = await tools.ExecuteAsync(new ProviderToolCall("c", "c", "image_generate",
                        """{"prompt":"sample"}""", JsonSerializer.SerializeToElement(new { })), Token);
                    Assert.True(result.IsError);
                    break;
                case "transcription":
                    await runtime.EstimateContextAsync("chat", configuration, Token);
                    break;
                case "select":
                    Assert.False(edit.SelectSavedKey("openai"));
                    break;
                case "preview":
                    await Assert.ThrowsAsync<InvalidOperationException>(() => edit.TranscribeSpeechAsync(Profile, [], Token));
                    break;
                default:
                    Assert.False(edit.TrySave(Profile, null, reuse: true));
                    break;
            }
        }, Token);
        await vault.DuringPause(consumer, () =>
        {
            runtime.SetProviderKey(Model.Provider, "replacement");
            Assert.Equal("replacement", runtime.ActiveConfiguration?.BearerToken);
        });
        Assert.Empty(runtime.ReadVoice(false).Profiles);
        Assert.False(runtime.HasVoiceKey(false, Profile));
        Assert.Equal(0, wire.Requests);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("rotate")]
    [InlineData("external")]
    [InlineData("independent")]
    public async Task VoiceSaveRechecksTheSourceAndCompensatesOnlyItsOwnWrite(string change)
    {
        using var vault = new PausedVault();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        Select(runtime);
        using var edit = ((IVoiceProfiles)runtime).BeginEdit(false, Profile, true);
        Assert.True(edit.SelectSavedKey("openai"));
        string target = Profile.Target(false);
        vault.Pause(target, afterWrite: true);
        var save = Task.Run(() => edit.TrySave(Profile, null, true), Token);
        await vault.DuringPause(save, () =>
        {
            Assert.False(runtime.HasVoiceKey(false, Profile));
            Assert.False(edit.TrySave(Profile, "other", false));
            if (change == "rename") runtime.RenameProvider(Model.Provider, "Renamed");
            else if (change == "rotate") runtime.SetProviderKey(Model.Provider, "replacement");
            else if (change == "external") vault.Set(PausedVault.ProviderTarget, "independent");
            else vault.Set(target, "independent");
        });
        Assert.False(await save);
        Assert.Empty(runtime.ReadVoice(false).Profiles);
        Assert.Equal(change == "independent" ? "independent" : null, vault.Get(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownWaitsForTheAcceptedVoiceChange(bool delete)
    {
        using var vault = new PausedVault();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        if (delete) runtime.SaveVoice(false, Profile, "old");
        vault.Pause(Profile.Target(false), afterWrite: true);
        var save = Task.Run(() =>
        {
            if (delete) runtime.DeleteVoice(false, Profile.Id);
            else runtime.SaveVoice(false, Profile, "next");
        }, Token);
        Task? close = null;
        await vault.DuringPause(save, () =>
        {
            Assert.Equal(delete, runtime.HasVoiceKey(false, Profile));
            close = runtime.DisposeAsync().AsTask();
            Assert.Same(close, runtime.DisposeAsync().AsTask());
            Assert.False(close.IsCompleted);
        });
        await close!;
        Assert.Equal(delete ? null : "next", vault.Get(Profile.Target(false)));
        Assert.Equal(delete ? null : Profile, runtime.ReadVoice(false).Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountActionReturnsToTheDispatcherBeforeCredentialRefresh(bool signIn)
    {
        using var vault = new PausedVault();
        using var http = new HttpClient(new Offline());
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http, providerVault: vault);
        Select(runtime);
        var account = new OpenCodeAccount(new MemoryOAuthCredentialStore(), http, openBrowser: _ => { });
        runtime.SetAccountsForTest(openCode: account);
        if (signIn) runtime.DeleteProvider(account.ProviderName);
        vault.Pause(PausedVault.ProviderTarget);
        var dispatch = Task.Run(() =>
        {
            if (signIn) runtime.StartAccountSignIn(account.ProviderName);
            else runtime.StartAccountSignOut(account.ProviderName);
        }, Token);
        Task? closing = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            await dispatch.WaitAsync(TimeSpan.FromSeconds(2), Token);
            runtime.CancelAccountAction(account.ProviderName);
            closing = runtime.DisposeAsync().AsTask();
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            vault.Release.Set();
            await Task.WhenAll(dispatch, closing ?? Task.CompletedTask);
        }
        Assert.False(account.SignedIn);
    }

    private sealed class Offline : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        }
    }

    private sealed class PausedVault : IProviderKeyVault, IDisposable
    {
        internal const string ProviderTarget = "OpenAI\u001flegacy";
        private readonly MemoryProviderKeyVault inner = new();
        private string? pause;
        private bool writing;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Release { get; } = new();
        internal void Pause(string target, bool afterWrite = false) => (pause, writing) = (target, afterWrite);
        public string? Get(string target)
        {
            var value = inner.Get(target);
            if (!writing) Wait(target);
            return value;
        }
        private void Wait(string target)
        {
            if (pause == target)
            {
                pause = null;
                Entered.TrySetResult();
                Release.Wait(Token);
            }
        }
        public void Set(string target, string? value)
        {
            inner.Set(target, value);
            if (writing) Wait(target);
        }
        public void Delete(string target) => Set(target, null);
        public void Dispose() => Release.Dispose();

        internal async Task DuringPause(Task blocked, Action independent)
        {
            Task? other = null;
            try
            {
                await Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
                other = Task.Run(independent, Token);
                await other.WaitAsync(TimeSpan.FromSeconds(2), Token);
                Assert.False(blocked.IsCompleted);
            }
            finally
            {
                Release.Set();
                await Task.WhenAll(blocked, other ?? Task.CompletedTask);
            }
        }
    }
}
