using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agora.Execution;
using Agora.Providers;
using Agora.Storage;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderBindingTests
{
    private static readonly DesktopModelReference Old = new("Relay", "m");
    private static readonly DesktopModelReference Renamed = new("Renamed", "m");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Add(DesktopRuntime runtime, DesktopModelReference reference, string host)
    {
        runtime.SaveProvider(new(reference.Provider, ProviderProtocol.OpenAiChat, "https://" + host + "/v1", false, [reference.Model]));
        runtime.SetEnabledModels([.. runtime.ReadEnabledModels(), reference]);
        Assert.NotNull(runtime.ReadChatModels(reference.Prefixed).Configuration);
    }

    private static void Save(DesktopRuntime runtime, string id, string model) =>
        runtime.Automation.SaveTask(new(id, "Scheduled", "example", "", null, model, "", "UTC"), DateTimeOffset.UtcNow);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedNameAfterRestartMustNotRedirectExistingScheduledTask(bool rename)
    {
        var paths = DesktopRuntimeTests.Paths();
        await using (var runtime = new DesktopRuntime(paths))
        {
            Add(runtime, Old, "original.example");
            Save(runtime, "existing", Old.Prefixed);
            if (rename) runtime.RenameProvider(Old.Provider, Renamed.Provider);
            else runtime.DeleteProvider(Old.Provider);
            Add(runtime, Old, "replacement.example");
        }
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var reopened = new DesktopRuntime(paths, http);
        Assert.NotNull(reopened.ReadChatModels(Old.Prefixed).Configuration);
        await reopened.RunTaskNowAsync("existing");
        Assert.Equal("failed", reopened.Automation.History.Single().Status);
        Assert.False(handler.Contacted.Task.IsCompleted);
        Assert.Equal(rename ? Renamed.Prefixed : null,
            reopened.Automation.TaskProviders.Resolve(reopened.Automation.Tasks.Single().Selection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamedProviderFollowsItsTaskAcrossTwoMovesAndReusedNames(bool restart)
    {
        var paths = DesktopRuntimeTests.Paths();
        using var handler = new Recorder();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(paths, client);
        var final = new DesktopModelReference("Final", Old.Model);
        Add(runtime, Old, "original.example");
        Save(runtime, "existing", Old.Prefixed);
        runtime.RenameProvider(Old.Provider, Renamed.Provider);
        runtime.RenameProvider(Renamed.Provider, final.Provider);
        Add(runtime, Old, "replacement.example");
        Add(runtime, Renamed, "second.example");
        Assert.Null(runtime.ReadChatModels(Old.Model).Selected);
        async Task Verify(DesktopRuntime owner)
        {
            var task = Assert.Single(owner.Automation.Tasks);
            Assert.Equal(final.Prefixed, owner.Automation.TaskProviders.Resolve(task.Selection));
            await owner.RunTaskNowAsync(task);
            Assert.Equal("original.example", await handler.Contacted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }
        if (restart)
        {
            await runtime.DisposeAsync();
            await using var reopened = new DesktopRuntime(paths, client);
            foreach (var model in new[] { final, Renamed, Old })
                Assert.NotNull(reopened.ReadChatModels(model.Prefixed).Configuration);
            await Verify(reopened);
        }
        else await Verify(runtime);
    }

    [Fact]
    public async Task ExplicitReselectionRebindsWhileOtherEditsAndScheduleChangesKeepTheOldOwner()
    {
        var paths = DesktopRuntimeTests.Paths();
        var now = DateTimeOffset.UtcNow;
        await using (var runtime = new DesktopRuntime(paths))
        {
            Add(runtime, Old, "original.example");
            Save(runtime, "existing", Old.Prefixed);
            var original = runtime.Automation.Tasks.Single();
            var picker = runtime.Automation.TaskProviders;
            runtime.DeleteProvider(Old.Provider);
            Add(runtime, Old, "replacement.example");
            var store = runtime.Automation;
            var enabled = store.SaveTaskEdit(original, original with { Enabled = true, Cron = "0 8 * * *" }, now);
            var disabled = store.SaveTaskEdit(enabled, enabled with { Enabled = false, Name = "New Name" }, now);
            Assert.Null(store.TaskProviders.Resolve(disabled.Selection));
            Assert.Null(store.TaskProviders.Resolve(picker.Select(Old.Prefixed)));
            var chosen = store.TaskProviders.Select(Old.Prefixed);
            var saved = store.SaveTaskEdit(disabled, disabled, now, chosen);
            Assert.NotEqual(original.Selection, saved.Selection);
            Assert.Equal(Old.Prefixed, store.TaskProviders.Resolve(saved.Selection));
            Assert.DoesNotContain("ProviderIdentity", JsonSerializer.Serialize(saved));
            Assert.DoesNotContain("desktopTaskProviderIds", NativeSettingsArchive.Capture(
                JsonNode.Parse(runtime.Settings.Read().Json)!.AsObject()).Values.ToJsonString());
        }
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var reopened = new DesktopRuntime(paths, http);
        Assert.NotNull(reopened.ReadChatModels(Old.Prefixed).Configuration);
        var latest = reopened.Automation.Tasks.Single();
        Assert.Equal(Old.Prefixed, reopened.Automation.TaskProviders.Resolve(latest.Selection));
        await reopened.RunTaskNowAsync(latest);
        Assert.Equal("replacement.example", await handler.Contacted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task DelayedTaskToolCannotBindToARecreatedProvider()
    {
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths());
        runtime.Settings.Update(root => root["automationToolsEnabled"] = true);
        Add(runtime, Old, "original.example");
        var tools = runtime.BuildTools("chat", runtime.ReadChatModels(Old.Prefixed).Configuration!, false);
        runtime.DeleteProvider(Old.Provider);
        Add(runtime, Old, "replacement.example");
        var outcome = await tools.ExecuteAsync(new ProviderToolCall("c", "c", "task_create",
            """{"name":"task","prompt":"example","cron":"0 9 * * *"}""", JsonSerializer.SerializeToElement(new { })), Ct);
        Assert.True(outcome.IsError);
        Assert.Empty(runtime.Automation.Tasks);
    }

    [Fact]
    public async Task OldPortableTasksRemainDisabledAndUnknownFieldsSurviveWithoutGrantingReplacementAccess()
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http);
        Add(runtime, Old, "original.example");
        runtime.DeleteProvider(Old.Provider);
        Add(runtime, Old, "replacement.example");
        Add(runtime, Renamed, "other.example");
        var oldRows = new[] { Old, Renamed }.Select(m => JsonSerializer.SerializeToElement(new
        {
            id = m.Provider, name = "Old task", prompt = "example", modelId = m.Prefixed, future = "retained"
        }));
        var store = runtime.Automation;
        store.ImportNativeDefinitions(AutomationStore.DecodeNativeTasks(oldRows), [], false);
        Assert.All(store.Tasks, task => Assert.False(task.Enabled));
        Assert.All(store.ExportNativeTasks(), row => Assert.Equal("retained", row.GetProperty("future").GetString()));
        await runtime.RunTaskNowAsync(Old.Provider);
        Assert.Equal("failed", store.History.Single().Status);
        Assert.False(handler.Contacted.Task.IsCompleted);
        await runtime.RunTaskNowAsync(Renamed.Provider);
        Assert.Equal("other.example", await handler.Contacted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    [InlineData("io")]
    [InlineData("permission")]
    public async Task VaultFailuresAreIsolatedAndRevokedToolsCannotRestoreTheBrokenSlot(string failure)
    {
        var vault = new Vault();
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http, providerVault: vault);
        var bad = new DesktopModelReference("OpenAI", "m");
        runtime.SetProviderKey(bad.Provider, "example");
        runtime.SetFetchedModels(bad.Provider, ["m", "other"]);
        runtime.SetEnabledModels([bad, bad with { Model = "other" }]);
        runtime.SelectProviderModel(bad);
        var stale = runtime.ReadChatModels(bad.Prefixed).Configuration!;
        Add(runtime, Old, "healthy.example");
        runtime.SelectProviderModel(Old);
        vault.Reads = 0;
        vault.Failure = failure;
        runtime.RefreshProviderBindings();
        Assert.Equal(1, vault.Reads);
        Assert.Equal("healthy.example", runtime.ActiveConfiguration?.Endpoint.Host);
        Assert.Equal(ProviderState.CredentialsUnavailable, runtime.ProviderStatus(runtime.GetProvider(bad.Provider)!).State);
        Assert.Equal(Old, Assert.Single(runtime.ReadChatModels(null).Choices).Reference);
        runtime.RegisterAutomationProvider(stale);
        Save(runtime, "unavailable", bad.Prefixed);
        await runtime.RunTaskNowAsync("unavailable");
        Assert.Equal("failed", runtime.Automation.History.Single().Status);
        Assert.False(handler.Contacted.Task.IsCompleted);
        vault.Failure = null;
        vault.Reads = 0;
        Assert.NotNull(runtime.ReadChatModels(bad.Prefixed).Configuration);
        Assert.Equal(1, vault.Reads);
    }

    [Fact]
    public async Task RefreshPublishesOneCompleteSelectionAndReadsEachKeyOnlyOnce()
    {
        var vault = new Vault();
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        var model = new DesktopModelReference("OpenAI", "example");
        runtime.SetProviderKey(model.Provider, "credential");
        runtime.SetFetchedModels(model.Provider, [model.Model, "second"]);
        runtime.SetEnabledModels([model, model with { Model = "second" }]);
        runtime.SelectProviderModel(model);
        Assert.NotNull(runtime.ReadChatModels(model.Prefixed).Configuration);
        Assert.NotNull(runtime.ReadChatModels("OpenAI:second").Configuration);
        var before = runtime.ActiveConfiguration!;
        var seen = new List<OpenAiChatConfiguration?>();
        vault.Reads = 0;
        vault.Reading = () => seen.Add(runtime.ActiveConfiguration);
        runtime.RefreshProviderBindings();
        Assert.Same(before, Assert.Single(seen));
        Assert.Equal(1, vault.Reads);
        Assert.NotSame(before, runtime.ActiveConfiguration);
        Assert.Equal(before.BearerToken, runtime.ActiveConfiguration!.BearerToken);
    }

    [Fact]
    public async Task UnexpectedRefreshFailureRevokesTheEntireCatalogButRetainsIndependentRegistrations()
    {
        var vault = new Vault();
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), http, providerVault: vault);
        Add(runtime, Old, "original.example");
        runtime.SelectProviderModel(Old);
        var stale = runtime.ReadChatModels(Old.Prefixed).Configuration!;
        runtime.RegisterAutomationProvider(new(new Uri("https://external.example/v1/chat/completions"), "external"));
        var bad = new DesktopModelReference("OpenAI", "b");
        runtime.SetProviderKey(bad.Provider, "example");
        runtime.SetFetchedModels(bad.Provider, [bad.Model]);
        runtime.SetEnabledModels([Old, bad]);
        Assert.NotNull(runtime.ReadChatModels(bad.Prefixed).Configuration);
        vault.Failure = "unknown";
        Assert.Throws<NotSupportedException>(runtime.RefreshProviderBindings);
        Assert.Null(runtime.ActiveConfiguration);
        runtime.RegisterAutomationProvider(stale);
        Save(runtime, "catalog", Old.Prefixed);
        await runtime.RunTaskNowAsync("catalog");
        Assert.Equal("failed", runtime.Automation.History.Single().Status);
        Assert.False(handler.Contacted.Task.IsCompleted);
        Save(runtime, "outside", "external");
        await runtime.RunTaskNowAsync("outside");
        Assert.Equal("external.example", await handler.Contacted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    private sealed class Vault : IProviderKeyVault
    {
        private readonly MemoryProviderKeyVault inner = new();
        internal string? Failure;
        internal Action? Reading;
        internal int Reads;
        public string? Get(string name)
        {
            if (name.StartsWith("OpenAI", StringComparison.Ordinal))
            {
                ++Reads;
                Reading?.Invoke();
                if (Failure != null) throw Failure switch
                {
                    "linux" => new CryptographicException(),
                    "windows" => new System.ComponentModel.Win32Exception(),
                    "io" => new IOException(),
                    "permission" => new UnauthorizedAccessException(),
                    _ => new NotSupportedException()
                };
            }
            return inner.Get(name);
        }
        public void Set(string provider, string? key) => inner.Set(provider, key);
        public void Delete(string provider) => inner.Delete(provider);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        internal TaskCompletionSource<string> Contacted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Contacted.TrySetResult(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }
}
