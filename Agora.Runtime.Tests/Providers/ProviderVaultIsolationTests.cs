using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class ProviderVaultIsolationTests
{
    private static readonly DesktopProviderInfo Source =
        new("Fixture", ProviderProtocol.OpenAiChat, "https://fixture.invalid/v1", false, []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedPreferencesCanCommitWhileTheVaultIsBusy(bool removing)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        vault.Pause = true;
        var save = Task.Run(() =>
        {
            if (removing) runtime.DeleteProvider(Source.Name);
            else runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one");
        }, token);
        Task? preference = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            preference = Task.Run(() =>
            {
                started.SetResult();
                runtime.Settings.Update(root => root["appLanguage"] = "pl");
            }, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await preference.WaitAsync(TimeSpan.FromSeconds(3), token);
            Assert.False(save.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(save, preference ?? Task.CompletedTask);
        }
        Assert.Equal("pl", runtime.Settings.Language.Read());
        Assert.Equal(removing ? null : "edited", runtime.GetProviderKey(Source.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedAddressOrKeyCatalogAbortsTheEditAndRestoresOnlyItsVaultWrites(bool address)
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        using var edit = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        edit.ChangeKey("one", "New", "edited");
        vault.AfterWrite = _ =>
        {
            vault.AfterWrite = null;
            runtime.Settings.Update(root =>
            {
                if (address) root["providers"]!.AsArray().Last()!["baseUrl"] = "https://changed.invalid";
                else root["providerKeys"]![Source.Name]!["keys"]![0]!["name"] = "Updated";
            });
        };
        Assert.False(edit.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
        Assert.Equal(address ? "https://changed.invalid" : Source.BaseUrl, runtime.GetProvider(Source.Name)!.BaseUrl);
        Assert.Equal(address ? "Primary" : "Updated", runtime.ReadProviderKeys(Source.Name).Single().Name);
        Assert.Equal("initial", runtime.GetProviderKey(Source.Name));
        Assert.Equal("initial", vault.Get(Source.Name));
        Assert.True(edit.KeysChanged);
    }

    [Fact]
    public async Task ReentrantReadersSeeOnlyPublishedKeysAndAnotherProviderCanCommitIndependently()
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        using var concurrent = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        concurrent.ChangeKey("one", "Concurrent", "concurrent");
        string? observed = null;
        bool? saved = null;
        vault.AfterWrite = _ =>
        {
            vault.AfterWrite = null;
            observed = runtime.GetProviderKey(Source.Name);
            saved = concurrent.TrySave(Source.Name, Source.Protocol, Source.BaseUrl);
            runtime.SaveProviderDraft(null, Source with { Name = "Other" }, [new("two", "Other", "second")], "two");
        };
        runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one");
        Assert.Equal("initial", observed);
        Assert.False(saved);
        Assert.Equal("edited", runtime.GetProviderKey(Source.Name));
        Assert.Equal("second", runtime.GetProviderKey("Other"));
        Assert.Null(concurrent.ReadForEdit("one"));
    }

    [Fact]
    public async Task FailureAfterAnIndependentKeyReplacementDoesNotCompensateOverTheNewerValue()
    {
        using var vault = new PausedVault(TestContext.Current.CancellationToken);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "initial")], "one");
        var before = runtime.Settings.Read().Json;
        vault.AfterWrite = target =>
        {
            if (target != Source.Name) return;
            vault.AfterWrite = null;
            vault.Set(Source.Name + "\u001fone", "independent");
            throw new IOException("Injected failure");
        };
        Assert.Throws<IOException>(() =>
            runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "edited")], "one"));
        Assert.Equal(before, runtime.Settings.Read().Json);
        Assert.Equal("independent", runtime.GetProviderKey(Source.Name));
        Assert.Equal("initial", vault.Get(Source.Name));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("keys")]
    [InlineData("chat")]
    [InlineData("remote")]
    [InlineData("refresh")]
    [InlineData("sync")]
    public async Task UnrelatedSchedulingAndReplacementCanProceedWhileReadingCredentials(string projection)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        var model = new DesktopModelReference("OpenAI", "x");
        runtime.SetProviderKey(model.Provider, "old");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        vault.PauseNextRead = true;
        string? Refresh()
        {
            runtime.RefreshProviderBindings();
            return runtime.ActiveConfiguration?.BearerToken;
        }
        using var client = new HttpClient(new UnexpectedNetwork());
        var reading = Task.Run(async () => projection switch
        {
            "sync" => (await runtime.SyncProviderModelsAsync(model.Provider, client, token)).Error,
            "refresh" => Refresh(),
            "chat" => runtime.ReadChatModels(model.Prefixed).Configuration?.BearerToken,
            "keys" => runtime.ReadProviderKeys(model.Provider).Single().Secret,
            "remote" => System.Text.Json.JsonSerializer.Serialize(runtime.Filo.Models.Read()),
            _ => runtime.GetProviderKey(model.Provider)
        }, token);
        Task? mutation = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mutation = Task.Run(() =>
            {
                started.SetResult();
                Assert.Equal("old", runtime.ActiveConfiguration?.BearerToken);
                if (projection == "remote") runtime.DeleteProvider(model.Provider);
                else runtime.SetProviderKey(model.Provider, "next");
            }, token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await mutation.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(reading.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(reading, mutation ?? Task.CompletedTask);
        }
        var value = await reading;
        if (projection == "remote") Assert.DoesNotContain(model.Prefixed, value);
        else if (projection == "sync") Assert.Contains("changed", value);
        else Assert.Equal("next", value);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("edit")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("keys")]
    public async Task SchedulingSeesOnlyPublishedCredentialsWhileAVaultMutationWaits(string operation)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SetFetchedModels(Source.Name, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        using var editor = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        using var concurrent = ((IProviderCatalogEditor)runtime).BeginConnectionEdit(Source)!;
        editor.ChangeKey("one", "Primary", "next");
        concurrent.ChangeKey("one", "Primary", "stale");
        vault.Pause = true;
        var save = Task.Run(() =>
        {
            switch (operation)
            {
                case "delete": runtime.DeleteProvider(Source.Name); break;
                case "rename": runtime.RenameProvider(Source.Name, "Other"); break;
                case "keys": runtime.SetProviderKey(Source.Name, "next"); break;
                case "edit": Assert.True(editor.TrySave(Source.Name, Source.Protocol, Source.BaseUrl)); break;
                default: runtime.SaveProviderDraft(Source.Name, Source, [new("one", "Primary", "next")], "one"); break;
            }
        }, token);
        Task? scheduler = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler = Task.Run(() =>
            {
                entered.SetResult();
                Assert.Equal("old", runtime.ActiveConfiguration?.BearerToken);
                Assert.Equal("old", runtime.GetProviderKey(Source.Name));
                Assert.Equal("old", runtime.ReadChatModels(model.Prefixed).Configuration?.BearerToken);
                Assert.False(concurrent.TrySave(Source.Name, Source.Protocol, Source.BaseUrl));
            }, token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await scheduler.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(save.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(save, scheduler ?? Task.CompletedTask);
        }
        Assert.Equal(operation is "delete" or "rename" ? null : "next", runtime.GetProviderKey(Source.Name));
        if (operation == "rename") Assert.Equal("old", runtime.GetProviderKey("Other"));
        else Assert.Equal(operation == "delete" ? null : "next", runtime.ActiveConfiguration?.BearerToken);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("save")]
    [InlineData("models")]
    [InlineData("built-in")]
    public async Task RefreshingAnotherProviderMustNotHoldTheSchedulerDuringPublication(string operation)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        var model = new DesktopModelReference("OpenAI", "x");
        runtime.SetProviderKey(model.Provider, "selected");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        if (operation == "built-in") runtime.DeleteProvider("Anthropic");
        vault.PauseTarget = model.Provider + "\u001flegacy";
        var write = Task.Run(() =>
        {
            switch (operation)
            {
                case "draft": runtime.SetProviderKey(Source.Name, "next"); break;
                case "delete": runtime.DeleteProvider(Source.Name); break;
                case "rename": runtime.RenameProvider(Source.Name, "Changed"); break;
                case "models": runtime.SetProviderModels(Source.Name, ["another"]); break;
                case "built-in": runtime.EnsureBuiltInProviderListed("Anthropic"); break;
                default: runtime.SaveProvider(Source with { BaseUrl = "https://changed.invalid" }); break;
            }
        }, token);
        Task? scheduler = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler = Task.Run(() =>
            {
                entered.SetResult();
                Assert.Equal("selected", runtime.ActiveConfiguration?.BearerToken);
                Assert.Equal("old", runtime.GetProviderKey(Source.Name));
                Assert.Equal(Source.BaseUrl, runtime.GetProvider(Source.Name)?.BaseUrl);
                runtime.Settings.Update(root => root["appLanguage"] = "pl");
            }, token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await scheduler.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(write.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(write, scheduler ?? Task.CompletedTask);
        }
        Assert.Equal("pl", runtime.Settings.Language.Read());
        Assert.Equal("selected", runtime.ActiveConfiguration?.BearerToken);
        Assert.Equal(operation switch { "draft" => "next", "rename" or "delete" => null, _ => "old" },
            runtime.GetProviderKey(Source.Name));
        if (operation == "rename") Assert.Equal("old", runtime.GetProviderKey("Changed"));
        if (operation == "save") Assert.Equal("https://changed.invalid", runtime.GetProvider(Source.Name)!.BaseUrl);
        if (operation == "models") Assert.Equal(["another"], runtime.GetProvider(Source.Name)!.Models);
        if (operation == "built-in") Assert.NotNull(runtime.GetProvider("Anthropic"));
    }

    [Fact]
    public async Task ShutdownJoinsAVaultWriteAndRejectsFurtherMutations()
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        vault.Pause = true;
        var write = Task.Run(() => runtime.SetProviderKey(Source.Name, "next"), token);
        Task? closing = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            closing = runtime.DisposeAsync().AsTask();
            Assert.Same(closing, runtime.DisposeAsync().AsTask());
            Assert.False(closing.IsCompleted);
            vault.Pause = false;
            Assert.Throws<ObjectDisposedException>(() => runtime.SetProviderKey("OpenAI", "x"));
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(write, closing ?? Task.CompletedTask);
        }
        Assert.Equal("next", vault.Get(Source.Name));
        Assert.Null(vault.Get("OpenAI"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ModelChangeLeavesTheChatAndSchedulerFreeAndRejectsReplacedCredentials(bool remote, bool external)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        await using var runtime = new DesktopRuntime(paths, providerVault: vault);
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        var chat = runtime.Store.ReadSnapshot("c")!.Conversation;
        var command = System.Text.Json.JsonSerializer.SerializeToElement(new { model = model.Prefixed });
        var mailbox = runtime.Host.OpenConversation(chat.Id);
        vault.PauseNextRead = true;
        Task change = remote ? runtime.Filo.PatchControlsAsync(chat, model, command, token, () => token.ThrowIfCancellationRequested())
            : runtime.SelectConversationModelAsync(chat, model);
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Empty(await mailbox.ReadQueueAsync().WaitAsync(TimeSpan.FromSeconds(2), token));
            if (external)
            {
                var other = new Agora.Storage.DesktopSettingsStore(paths);
                other.Update(root => root["providers"]!.AsArray().Last()!["baseUrl"] = "https://changed.invalid");
            }
            else await Task.Run(() => runtime.SetProviderKey(model.Provider, "next"), token)
                .WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(change.IsCompleted);
        }
        finally { vault.Continue.Set(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => change);
        Assert.Equal(chat.ModelId, runtime.Store.ReadConversationModel(chat.Id));
        Assert.Equal(external ? "old" : "next", runtime.GetProviderKey(model.Provider));
    }

    [Fact]
    public async Task RemoteSettingsDeniedDuringCredentialLookupCannotReachTheMailbox()
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        await using var runtime = new DesktopRuntime(paths, providerVault: vault);
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        var chat = runtime.Store.ReadSnapshot("c")!.Conversation;
        var command = System.Text.Json.JsonSerializer.SerializeToElement(new { op = "settings", id = chat.Id, model = model.Prefixed });
        using var session = new FiloSession(runtime);
        vault.PauseNextRead = true;
        bool enabled = true;
        var change = Task.Run(() => session.DispatchAsync(command, token, () => Volatile.Read(ref enabled)), token);
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Volatile.Write(ref enabled, false);
        }
        finally { vault.Continue.Set(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => change);
        Assert.Equal(chat.ModelId, runtime.Store.ReadConversationModel(chat.Id));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("refresh")]
    [InlineData("global")]
    [InlineData("conversation")]
    public async Task RemotePreparationRechecksAuthorityAndMergesIndependentChangesInTheMailbox(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var vault = new PausedVault(token);
        var paths = DesktopRuntimeTests.Paths();
        Directory.CreateDirectory(paths.Root);
        using (NativeConversationArchiveTests.Seed(paths.Database)) { }
        await using var runtime = new DesktopRuntime(paths, providerVault: vault);
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        var chat = runtime.Store.ReadSnapshot("c")!.Conversation;
        var command = System.Text.Json.JsonSerializer.SerializeToElement(new { model = model.Prefixed });
        int reads = vault.ReadCount;
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        using var release = new ManualResetEventSlim();
        var mailbox = runtime.Host.OpenConversation(chat.Id);
        var held = mailbox.InvokeAsync(() => { release.Wait(token); return true; }, token);
        Task change = runtime.Filo.PatchControlsAsync(chat, model, command, request.Token, () =>
        {
            request.Token.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref checks) == 2) prepared.TrySetResult();
        });
        try
        {
            await prepared.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (scenario == "cancel")
            {
                request.Cancel();
                request.Dispose();
            }
            else if (scenario == "refresh") runtime.RefreshProviderBindings();
            else if (scenario == "global") runtime.Settings.Update(root => root["appLanguage"] = "pl");
            else runtime.Store.PatchConversationSettings(chat.Id, new() { ["future"] = 10 }, chat.DataChangedAt + 1);
        }
        finally
        {
            release.Set();
            await held;
        }

        if (scenario == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change);
            Assert.Equal(chat.ModelId, runtime.Store.ReadConversationModel(chat.Id));
            return;
        }
        await change;
        Assert.Equal(model.Prefixed, runtime.Store.ReadConversationModel(chat.Id));
        if (scenario == "global") Assert.Equal("pl", runtime.Settings.Language.Read());
        else if (scenario == "conversation") Assert.Equal(10, runtime.Store.ReadConversationSettings(chat.Id)!["future"]!.GetValue<int>());
        Assert.Equal(scenario == "refresh" ? 2 : 1, vault.ReadCount - reads);
    }

    [Fact]
    public async Task StopTargetsOnlyTheSeenRunEvenWhileASettingsRequestWaitsForCredentials()
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        using var handler = new RunningProvider();
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client, providerVault: vault);
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        using var session = new FiloSession(runtime);
        var config = runtime.ReadChatModels(model.Prefixed).Configuration!;
        var run = (await runtime.Filo.SendAsync(new("c", "x", "first", config, false), token)).Run!;
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        Task<object> Dispatch(object action, Func<bool>? enabled = null) =>
            session.DispatchAsync(System.Text.Json.JsonSerializer.SerializeToElement(action), token, enabled);
        Task<object> Stop(string? turnId, Func<bool>? enabled = null) => Dispatch(new { op = "stop", id = "c", turnId }, enabled);
        string first = run.Identity.RunId!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stop(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stop(" "));
        await Assert.ThrowsAsync<InvalidDataException>(() => Dispatch(new { op = "stop", id = "c", turnId = first, uploadIds = new[] { "x" } }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Stop(first, () => false));
        Assert.False(run.Completion.IsCompleted);

        vault.PauseNextRead = true;
        var editing = Task.Run(() => Dispatch(new { op = "settings", id = "c", model = model.Prefixed }), token);
        Task<object>? stopping = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            stopping = Stop(first);
            await stopping.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(editing.IsCompleted);
            await run.Completion.WaitAsync(token);
        }
        finally
        {
            vault.Continue.Set();
            await editing;
            if (stopping != null) await stopping;
        }
        await runtime.Filo.SendAsync(new("c", "y", "second", config, true), token);
        await handler.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        string CurrentRun() => Assert.Single(runtime.Store.ReadSnapshot("c")!.Runs, run => run.IsLive).Id;
        var second = CurrentRun();
        Assert.NotEqual(first, second);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stop(first));
        Assert.Equal(second, CurrentRun());
        await Stop(second);
    }

    private sealed class RunningProvider : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Restarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Started.TrySetResult()) Restarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData("default")]
    [InlineData("toggle")]
    [InlineData("enabled")]
    [InlineData("fetched")]
    [InlineData("add")]
    [InlineData("delete")]
    public async Task ModelPublicationAllowsSchedulingWhileCredentialsArePending(string operation)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        var one = new DesktopModelReference(Source.Name, "x");
        var two = one with { Model = "y" };
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        var custom = one with { Model = "custom" };
        runtime.SetFetchedModels(Source.Name, [one.Model, two.Model]);
        runtime.SetEnabledModels([one, two]);
        if (operation == "delete") runtime.SaveCustomModel(null, custom);
        runtime.SelectProviderModel(one);
        var view = ((IModelSettings)runtime).ReadSelection();
        int reads = vault.ReadCount;
        vault.PauseNextRead = true;
        var mutation = Task.Run(() =>
        {
            switch (operation)
            {
                case "default": view.SelectDefault(two); break;
                case "add": view.SaveCustomModel(null, custom, "alias"); break;
                case "delete": view.SaveCustomModel(custom, null); break;
                case "toggle": view.SetEnabled(one, false); break;
                case "enabled": runtime.SetEnabledModels([one]); break;
                default: runtime.SetFetchedModels(Source.Name, [one.Model]); break;
            }
        }, token);
        Task? scheduler = null;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            scheduler = Task.Run(() =>
            {
                Assert.Equal(one.Model, runtime.ActiveConfiguration?.ApiModel);
                Assert.Equal(one, ((IModelSettings)runtime).ReadSelection().Active);
                Assert.Equal(view.Enabled, runtime.ReadEnabledModels());
            }, token);
            await scheduler.WaitAsync(TimeSpan.FromSeconds(2), token);
            Assert.False(mutation.IsCompleted);
        }
        finally
        {
            vault.Continue.Set();
            await Task.WhenAll(mutation, scheduler ?? Task.CompletedTask);
        }

        var selected = operation is "default" or "toggle" ? two : one;
        Assert.Equal(selected.Model, runtime.ActiveConfiguration?.ApiModel);
        Assert.Equal(selected, ((IModelSettings)runtime).ReadSelection().Active);
        DesktopModelReference[] expected = operation switch
        {
            "default" or "delete" => [one, two],
            "add" => [one, two, custom],
            _ => [selected]
        };
        Assert.Equal(expected, runtime.ReadEnabledModels());
        Assert.Equal(1, vault.ReadCount - reads);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("toggle")]
    [InlineData("add")]
    [InlineData("delete")]
    [InlineData("enabled")]
    [InlineData("fetched")]
    [InlineData("recreate")]
    [InlineData("catalog")]
    public async Task AnOutstandingCatalogActionCannotTargetTheReplacementConnection(string operation)
    {
        var token = TestContext.Current.CancellationToken;
        using var vault = new PausedVault(token);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: vault);
        var one = new DesktopModelReference(Source.Name, "x");
        var two = one with { Model = "y" };
        var custom = one with { Model = "custom" };
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(Source.Name, [one.Model, two.Model]);
        runtime.SetEnabledModels([one, two]);
        if (operation == "delete") runtime.SaveCustomModel(null, custom);
        runtime.SelectProviderModel(one);
        var view = ((IModelSettings)runtime).ReadSelection();
        vault.PauseNextRead = true;
        var mutation = Task.Run(() =>
        {
            switch (operation)
            {
                case "recreate":
                case "default": view.SelectDefault(two); break;
                case "catalog": view.SaveCustomModel(null, custom); break;
                case "toggle": view.SetEnabled(one, false); break;
                case "add": view.SaveCustomModel(null, custom); break;
                case "delete": view.SaveCustomModel(custom, null); break;
                case "enabled": runtime.SetEnabledModels([one]); break;
                default: runtime.SetFetchedModels(Source.Name, [one.Model]); break;
            }
        }, token);
        string saved;
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await Task.Run(() =>
            {
                if (operation == "recreate")
                {
                    runtime.DeleteProvider(Source.Name);
                    runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
                    runtime.SetFetchedModels(Source.Name, [one.Model, two.Model]);
                    runtime.SetEnabledModels([one, two]);
                    runtime.SelectProviderModel(one);
                }
                else if (operation == "catalog") runtime.SetFetchedModels(Source.Name, [one.Model, "z"]);
                else runtime.SetProviderKey(Source.Name, "next");
            }, token).WaitAsync(TimeSpan.FromSeconds(3), token);
            saved = runtime.Settings.Read().Json;
        }
        finally { vault.Continue.Set(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => mutation);
        Assert.Equal(saved, runtime.Settings.Read().Json);
        Assert.Equal(operation is "recreate" or "catalog" ? "old" : "next", runtime.ActiveConfiguration?.BearerToken);
        Assert.Equal(one.Model, runtime.ActiveConfiguration?.ApiModel);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("replacement")]
    [InlineData("preferences")]
    public async Task FetchedModelsRecheckTheirOriginBeforePublishingAndNeverRepeatTheRequest(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var vault = new PausedVault(token);
        using var handler = new FetchedCatalog(vault);
        using var client = new HttpClient(handler);
        await using var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), client, providerVault: vault);
        var model = new DesktopModelReference(Source.Name, "x");
        runtime.SaveProviderDraft(null, Source, [new("one", "Primary", "old")], "one");
        runtime.SetFetchedModels(model.Provider, [model.Model]);
        runtime.SetEnabledModels([model]);
        runtime.SelectProviderModel(model);
        var sync = Task.Run(() => runtime.SyncProviderModelsAsync(Source.Name, request.Token), token);
        try
        {
            await vault.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (scenario == "cancel") request.Cancel();
            if (scenario == "replacement") runtime.SetProviderKey(Source.Name, "next");
            if (scenario == "preferences") runtime.Settings.Update(root => root["appLanguage"] = "pl");
        }
        finally { vault.Continue.Set(); }
        if (scenario == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
        else if (scenario == "replacement") Assert.Contains("changed", (await sync).Error);
        else
        {
            Assert.Null((await sync).Error);
            Assert.Equal("pl", runtime.Settings.Language.Read());
        }
        Assert.Equal(1, handler.Requests);
        Assert.Equal(scenario == "replacement" ? "next" : "old", runtime.ActiveConfiguration?.BearerToken);
        Assert.Equal(scenario == "preferences" ? ["x", "y"] : new[] { "x" }, runtime.ReadFetchedModels()[Source.Name]);
    }

    private sealed class FetchedCatalog(PausedVault vault) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            vault.PauseNextRead = true;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"x"},{"id":"y"}]}""")
            });
        }
    }

    private sealed class UnexpectedNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A changed credential must not reach the transport.");
    }

    private sealed class PausedVault(CancellationToken token) : IProviderKeyVault, IDisposable
    {
        private readonly MemoryProviderKeyVault inner = new();
        internal bool Pause;
        internal Action<string>? AfterWrite;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Continue { get; } = new();
        internal bool PauseNextRead;
        internal string? PauseTarget;
        internal int ReadCount;
        public string? Get(string provider)
        {
            Interlocked.Increment(ref ReadCount);
            var value = inner.Get(provider);
            if (PauseNextRead || PauseTarget == provider)
            {
                PauseTarget = null;
                PauseNextRead = false;
                Entered.TrySetResult();
                Continue.Wait(token);
            }
            return value;
        }
        public void Set(string provider, string? secret)
        {
            if (Pause)
            {
                Entered.TrySetResult();
                Continue.Wait(token);
            }
            inner.Set(provider, secret);
            AfterWrite?.Invoke(provider);
        }
        public void Delete(string provider) => Set(provider, null);
        public void Dispose() => Continue.Dispose();
    }
}
