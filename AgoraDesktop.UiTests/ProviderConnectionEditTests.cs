using Agora.Execution;
using Agora.Providers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static AgoraDesktop.UiTests.WindowChecks;

namespace AgoraDesktop.UiTests;

internal sealed class ProviderConnectionEditTests(MainWindow testWindow, FakeProvider testProvider) : WindowFixture(testWindow, testProvider)
{
    internal async Task ProviderConnectionEditAsync(DesktopRuntime runtime)
    {
        const string name = "EditorFixture", row = "SettingsProviderEditorFixture";
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        var original = new DesktopProviderInfo(name, ProviderProtocol.OpenAiChat, "https://old.invalid", false, []);
        runtime.SaveProviderDraft(null, original, [new("first", "Primary", "fixture-primary")], "first");
        Click("SettingsNavsearch");
        await UntilAsync(() => Ready() && Lookup<Button>("AccessPastConversations") is { IsLoaded: true },
            "Leave the providers list before loading an added connection");
        Click("SettingsNavprovider");
        await UntilAsync(() => Ready() && Lookup<Button>(row) is { IsLoaded: true }, "Provider fixture listed");
        Click(row);
        await UntilAsync(() => Ready() && Lookup<Button>("ProviderEditorKey0") is { IsLoaded: true },
            "Provider editor loads a masked key summary");
        Check(Find<Button>("ProviderEditorKey0").GetVisualDescendants().OfType<TextBlock>()
            .Any(label => label.Text == "fixt••••••••mary"), "The provider list previews a key without rendering it in full");
        Click("ProviderEditorAddKey");
        await UntilAsync(() => Lookup<TextBox>("ProviderKeySecret") is { IsLoaded: true }, "New provider key input opens");
        var secret = Find<TextBox>("ProviderKeySecret");
        Find<TextBox>("ProviderKeyName").Text = "测试";
        secret.Text = "draft-secret";
        Click("ConfirmProviderKey");
        await UntilAsync(() => !secret.IsLoaded && secret.Text == "" && Lookup<Button>("ProviderEditorKey1") is { IsLoaded: true },
            "Closing the key dialog clears its secret and only updates the local draft");
        Click("ProviderEditorKey1");
        Check(runtime.GetProviderKey(name) == "fixture-primary", "Choosing a draft key does not mutate the current connection");
        var save = Find<Button>("ProviderEditorSave");
        var replacement = original with { BaseUrl = "https://new.invalid" };
        runtime.SaveProviderDraft(name, replacement, [new("second", "New", "replacement")], "second");
        Click("ProviderEditorSave");
        await UntilAsync(() => Lookup<TextBlock>("ProviderEditorError") is { IsVisible: true },
            "A conflicting connection edit remains open with a visible error");
        Check(Find<TextBox>("ProviderEditorBaseUrl").Text == original.BaseUrl && runtime.GetProviderKey(name) == "replacement"
            && runtime.GetProvider(name)!.BaseUrl == replacement.BaseUrl, "The original draft cannot overwrite the replacement connection");
        foreach (var destination in new[] { "SettingsNavsearch", "SettingsNavBack" })
        {
            Click(destination);
            await UntilAsync(() => Lookup<Button>("CancelProviderDiscard") is { IsLoaded: true },
                "Keep a conflicted provider draft when leaving from " + destination);
            Click("CancelProviderDiscard");
            await UntilAsync(() => Lookup<Button>("CancelProviderDiscard") == null, "Provider dismissal cancelled");
            Check(save.IsLoaded && Find<Button>("ProviderEditorKey1").IsLoaded &&
                Find<TextBox>("ProviderEditorBaseUrl").Text == original.BaseUrl && runtime.GetProviderKey(name) == "replacement",
                "Cancelled navigation preserves the provider draft and leaves the replacement key untouched");
        }
        Click("SettingsBack");
        await UntilAsync(() => Lookup<Button>("ConfirmProviderDiscard") is { IsLoaded: true }, "Discard only after confirmation");
        Click("ConfirmProviderDiscard");
        await UntilAsync(() => !save.IsLoaded && Ready() && Lookup<Button>(row) is { IsLoaded: true },
            "Discard returns to the updated catalog");
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(row);
        await UntilAsync(() => Ready() && Lookup<TextBox>("ProviderEditorBaseUrl") is { IsLoaded: true, Text: "https://new.invalid" },
            "Reopening reads the replacement address");
        Find<TextBox>("ProviderEditorName").Text = "EditorRenamed";
        Click("ProviderEditorSave");
        await UntilAsync(() => Ready() && Lookup<Button>("SettingsProviderEditorRenamed") is { IsLoaded: true },
            "A fresh editor saves its own connection");
        Check(runtime.GetProviderKey("EditorRenamed") == "replacement" && runtime.GetProviderKey(name) == null,
            "A fresh rename moves only the replacement credentials");
        runtime.DeleteProvider("EditorRenamed");
    }
}
