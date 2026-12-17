using Agora.Execution;
using Agora.Providers;
using Xunit;

namespace Agora.Runtime.Tests;

public sealed class CustomModelEditorTests
{
    private static readonly DesktopModelReference First = new("Relay", "api:latest");
    private static readonly DesktopModelReference Second = new("Other", "vendor/model");

    private static DesktopRuntime Create()
    {
        var runtime = new DesktopRuntime(DesktopRuntimeTests.Paths(), providerVault: new MemoryProviderKeyVault());
        foreach (string name in new[] { First.Provider, Second.Provider })
            runtime.SaveProvider(new(name, ProviderProtocol.OpenAiChat, "https://example.invalid/v1", false, []));
        return runtime;
    }

    [Fact]
    public async Task AddingEnablesTheFirstModelAndMovingItRetainsItsSelectionAndReferences()
    {
        await using var runtime = Create();
        runtime.SaveCustomModel(null, First, "First", false);
        Assert.Equal(First, Assert.Single(runtime.ReadEnabledModels()));
        Assert.Equal("First", runtime.ReadChatModels(null).Selected?.Label);
        runtime.Settings.Update(root =>
        {
            root["titleGenerationModel"] = First.Prefixed;
            root["contextCompactModel"] = First.Prefixed;
            root["imageTranscriptionEnabledModels"] = new System.Text.Json.Nodes.JsonArray(First.Prefixed);
        });

        runtime.SaveCustomModel(First, Second, "Changed", true);
        Assert.Empty(runtime.GetProvider(First.Provider)!.Models);
        Assert.Equal(Second.Model, Assert.Single(runtime.GetProvider(Second.Provider)!.Models));
        Assert.Equal(Second, Assert.Single(runtime.ReadEnabledModels()));
        Assert.Equal(Second, runtime.ReadChatModels(null).Selected?.Reference);
        Assert.Equal("Changed (Other)", runtime.ReadChatModels(null).Selected?.Label);
        Assert.Null(runtime.ModelProviderNameOverride(First));
        Assert.DoesNotContain(First.Prefixed, runtime.ReadModelAliases().Keys);
        var root = runtime.Settings.Read().Element;
        Assert.Equal(Second.Prefixed, root.GetProperty("titleGenerationModel").GetString());
        Assert.Equal(Second.Prefixed, root.GetProperty("contextCompactModel").GetString());
        Assert.Equal(Second.Prefixed, root.GetProperty("imageTranscriptionEnabledModels")[0].GetString());
        Assert.Equal(Second.Prefixed, root.GetProperty("customModels")[0].GetString());
    }

    [Fact]
    public async Task AConflictingMoveOrStaleEditCannotOverwriteTheCatalog()
    {
        await using var runtime = Create();
        runtime.SaveCustomModel(null, First, "First", false);
        runtime.SaveCustomModel(null, Second, "Second", true);
        string before = runtime.Settings.Read().Json;
        Assert.Throws<InvalidOperationException>(() => runtime.SaveCustomModel(First, Second));
        Assert.Throws<InvalidOperationException>(() => runtime.SaveCustomModel(null, First));
        Assert.Throws<InvalidOperationException>(() => runtime.SaveCustomModel(new("Relay", "removed"), First));
        Assert.Equal(before, runtime.Settings.Read().Json);
        runtime.SaveCustomModel(First, null);
        Assert.Equal(Second, runtime.ReadChatModels(null).Selected?.Reference);
        Assert.Null(runtime.ModelProviderNameOverride(First));
    }

    [Fact]
    public async Task ProviderChangesKeepCustomModelsAndDisplayPreferencesInSync()
    {
        await using var runtime = Create();
        runtime.SaveCustomModel(null, First, "First", false);
        runtime.Settings.Update(root => root["titleGenerationModel"] = First.Prefixed);
        runtime.RenameProvider(First.Provider, "Renamed");
        var moved = new DesktopModelReference("Renamed", First.Model);
        Assert.Equal(moved, Assert.Single(runtime.ReadEnabledModels()));
        Assert.False(runtime.ModelProviderNameOverride(moved));
        Assert.Equal("First", runtime.ReadModelAliases()[moved.Prefixed]);
        var root = runtime.Settings.Read().Element;
        Assert.Equal(moved.Prefixed, root.GetProperty("customModels")[0].GetString());
        Assert.Equal(moved.Prefixed, root.GetProperty("titleGenerationModel").GetString());
        runtime.DeleteProvider(moved.Provider);
        Assert.Null(runtime.ModelProviderNameOverride(moved));
        Assert.Empty(runtime.ReadModelAliases());
        Assert.Equal(0, runtime.Settings.Read().Element.GetProperty("customModels").GetArrayLength());
    }

    [Fact]
    public async Task ADisabledModelStaysDisabledAndExplicitNameVisibilitySurvivesAliasChanges()
    {
        await using var runtime = Create();
        runtime.SaveCustomModel(null, First, "Name", true);
        runtime.SetEnabledModels([]);
        runtime.SaveCustomModel(First, Second, null, false);
        Assert.Empty(runtime.ReadEnabledModels());
        Assert.Empty(runtime.ReadModelAliases());
        runtime.SetModelAlias(Second, "Renamed");
        Assert.False(runtime.ModelProviderNameOverride(Second));
        runtime.SetEnabledModels([Second]);
        Assert.Equal("Renamed", runtime.ReadChatModels(Second.Prefixed).Selected?.Label);
    }
}
