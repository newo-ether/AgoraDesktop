using Agora.Execution;
using Agora.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AgoraDesktop.UiTests;

internal sealed partial class WindowTests
{
    private static readonly DesktopModelReference Fetched = new("OpenAI", "gpt-4o");
    private static readonly DesktopModelReference Custom = new("OpenAI", "fixture-private");
    private static readonly DesktopModelReference Unknown = new("OpenAI", "fixture-unknown");

    public static async Task CheckModelContextAsync(IClassicDesktopStyleApplicationLifetime desktop, int width)
    {
        if (width == 1280) await CheckProviderSyncAsync();
        var directory = Directory.CreateTempSubdirectory("Agora-ModelContext-");
        try
        {
            using var provider = new FakeProvider();
            using var client = new HttpClient(provider);
            await using var runtime = new DesktopRuntime(new DesktopDataPaths(directory.FullName), client);
            bool narrow = width == 480;
            (DesktopModelReference Model, bool Budget)[] thinking =
            [
                (new("OpenAI", "gpt-6.3-astra"), false),
                (new("Google", "gemini-2.5-flash"), true),
                (new("Google", "gemini-3.1-pro-preview"), false),
                (new("Anthropic", "claude-opus-4-7"), false),
                (new("Qwen", "qwen4-max"), true)
            ];
            DesktopModelReference[] fetched = [Fetched, Unknown, .. thinking.Select(pair => pair.Model)];
            foreach (var group in fetched.GroupBy(model => model.Provider))
            {
                runtime.SetProviderKey(group.Key, "test-only-fake-key");
                runtime.SetFetchedModels(group.Key, group.Select(model => model.Model).ToArray());
            }
            runtime.SaveCustomModel(null, Custom);
            runtime.SetEnabledModels([.. fetched, Custom]);
            runtime.Settings.Update(root =>
            {
                root["activeProvider"] = Fetched.Provider;
                root["activeModel"] = Fetched.Model;
                root["contextTokenBudget"] = 32768;
                root["thinkingEnabled"] = true;
                root["thinkingBudgetEnabled"] = true;
                root["thinkingBudgetTokens"] = 8192;
                root["appLanguage"] = narrow ? "zh" : "en";
                root["themeMode"] = narrow ? "DARK" : "LIGHT";
                root["reduceMotion"] = narrow;
                root["desktopAutoUpdateCheck"] = false;
            });
            var host = new MainWindow(runtime)
            {
                Width = width, MinWidth = width, Height = 760, ShowInTaskbar = false, ShowActivated = false
            };
            desktop.MainWindow = host;
            host.Show();
            try
            {
                var test = new WindowTests(host, provider);
                await test.ContextLabelAsync("125K");
                await CheckSharedControlsAsync();
                await test.ModelEditorsAsync(runtime, narrow);
                await test.ContextLabelAsync("77K");
                await test.SwitchContextAsync(runtime, Custom);
                await test.ContextLabelAsync("2M");
                await test.AdvancedContextAsync("2M", false);
                test.Find<Slider>("AdvancedSlider_contextWindow").Value = 1;
                await test.DismissModelDialogAsync("SaveAdvanced");
                await test.ContextLabelAsync("8K");
                await test.SwitchContextAsync(runtime, Fetched);
                await test.AdvancedContextAsync("8K", true);
                test.Click("AdvancedReset_contextWindow");
                Check(test.Find<TextBlock>("AdvancedValue_contextWindow").Text == "77K", "reset restores this model's window");
                await test.DismissModelDialogAsync("SaveAdvanced");
                await test.ContextLabelAsync("77K");
                await test.SwitchContextAsync(runtime, Unknown);
                await test.ContextLabelAsync("32K");
                foreach (var (model, budget) in thinking)
                {
                    await test.SwitchContextAsync(runtime, model);
                    await test.CheckBudgetPanelAsync(budget);
                }
                await test.CheckRepeatedSheetAsync();
                Check(provider.Requests == 0, "model settings and context previews do not send a generation");
            }
            finally { host.Close(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckSharedControlsAsync()
    {
        var dialog = new MaterialPageDialog("Test", reduced: true);
        var save = MaterialControls.DialogAction("Save", "TestSave");
        var cancel = dialog.AddActions("TestCancel", save);
        Check(dialog.Section.Children.Last() == dialog.Footer &&
            dialog.Footer.Children.SequenceEqual(new Control[] { cancel, save }) &&
            cancel.Name == "TestCancel" && AutomationProperties.GetName(cancel) == UiText.Get("Cancel") &&
            !cancel.IsDefault && !save.IsDefault, "dialog keeps localized Cancel first without implicit acceptance");
        dialog.CanDismiss = false;
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!dialog.Completion.IsCompleted, "busy dialog ignores Cancel");
        dialog.CanDismiss = true;
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await dialog.Completion.WaitAsync(TimeSpan.FromSeconds(2)) == null, "Cancel returns no selection");

        var commits = new List<double>();
        var slider = new DesktopSettingsSlider("TestSlider", "Context Window", null, RoundedIcons.Memory,
            0, 5, 0, true, true, value => value.ToString(), commits.Add).Input;
        slider.Value = 1;
        slider.Value = 2;
        Check(commits.Count == 0, "slider changes provide feedback before commitment");
        slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Right });
        slider.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        slider.Value = 3;
        slider.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        Check(commits.SequenceEqual(new double[] { 2, 3 }), "keyboard release and focus loss commit each change once");
    }

    private Task ContextLabelAsync(string budget) => UntilAsync(
        () => Lookup<Button>("ContextButton") is { } button &&
            AutomationProperties.GetName(button)?.Contains("/ " + budget, StringComparison.Ordinal) == true,
        "composer context updates to " + budget);

    private async Task ModelEditorsAsync(DesktopRuntime runtime, bool narrow)
    {
        if (!Find<Border>("Drawer").IsHitTestVisible) Click("DrawerToggle");
        await UntilAsync(() => Find<Button>("SettingsButton").IsEffectivelyVisible, "settings available");
        Click("SettingsButton");
        string nav = narrow ? "SettingsHomemodels" : "SettingsNavmodels";
        bool Ready() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") is { IsTransitioning: false };
        await UntilAsync(() => Ready() && Lookup<Button>(nav) is { IsEffectivelyVisible: true }, "model settings entry");
        Click(nav);
        const string fetchedGroup = "SettingsModelGroupautoOpenAI";
        const string fetchedEdit = "FetchedEditOpenAIgpt4o";
        await UntilAsync(() => Ready() && Lookup<Button>(fetchedGroup) is { IsEffectivelyVisible: true }, "model groups");
        Click(fetchedGroup);
        await ModelSelectionConflictsAsync(runtime);
        var field = await OpenContextEditorAsync(fetchedEdit);
        Check(string.IsNullOrEmpty(field.Text) && Find<TextBlock>("ModelContextHint").Text ==
            UiText.Format("Matched model · %1$s tokens", 128000.ToString("N0")), "catalog hint without an override");
        field.Text = "127";
        Check(!Find<Button>("ConfirmRenameModel").IsEnabled, "reject a value below 128");
        field.Text = "77K";
        Find<TextBox>("RenameModelAlias").Text = "Fetched fixture";
        await DismissModelDialogAsync("ConfirmRenameModel");
        Check(runtime.ModelContextOverride(Fetched) == 78848, "fetched model stores K tokens under its original ID");
        field = await OpenContextEditorAsync(fetchedEdit);
        Check(field.Text == "78848", "fetched value survives reopening");
        field.Text = "";
        await DismissModelDialogAsync("CancelRenameModel");
        Check(runtime.ModelContextOverride(Fetched) == 78848, "cancel preserves the saved value");

        Click("SettingsModelGroupmanualOpenAI");
        const string customEdit = "CustomEditOpenAIfixtureprivate";
        field = await OpenContextEditorAsync(customEdit);
        Check(Find<TextBlock>("ModelContextHint").Text == UiText.Format("Global default · %1$s tokens", 32768.ToString("N0")),
            "unknown custom model shows the global fallback");
        field.Text = "100000001";
        Check(!Find<Button>("ConfirmCustomModelEdit").IsEnabled, "reject a value above the upper bound");
        field.Text = "2M";
        await DismissModelDialogAsync("ConfirmCustomModelEdit");
        Check(runtime.ModelContextOverride(Custom) == 2097152, "custom model keeps a window above the largest preset");
        field = await OpenContextEditorAsync(customEdit);
        Check(field.Text == "2097152", "custom value survives reopening");
        field.Text = "";
        await DismissModelDialogAsync("ConfirmCustomModelEdit");
        Check(runtime.ModelContextOverride(Custom) == null, "clearing a model window restores automatic lookup");
        await OpenContextEditorAsync(customEdit);
        runtime.SaveCustomModel(Custom, Custom, context: new ModelContextEdit(2097152));
        Find<TextBox>("CustomModelEditAlias").Text = "Custom fixture";
        await DismissModelDialogAsync("ConfirmCustomModelEdit");
        Check(runtime.ModelContextOverride(Custom) == 2097152, "alias-only edit preserves a concurrent context change");
        if (narrow)
        {
            Click("SettingsBack");
            await UntilAsync(() => Ready() && Lookup<Button>(nav) != null, "settings overview");
        }
        Click(narrow ? "SettingsBack" : "SettingsNavBack");
        await UntilAsync(() => Lookup<DesktopSettingsNavigation>("SettingsNavigation") == null, "back to composer");
    }

    private async Task ModelSelectionConflictsAsync(DesktopRuntime runtime)
    {
        var label = UiText.Format("Disable %1$s", Fetched.Provider + " " + Fetched.Model);
        MaterialCheckBox? EnabledBox() => window.GetVisualDescendants().OfType<MaterialCheckBox>()
            .FirstOrDefault(box => box.IsLoaded && box.IsEffectivelyVisible && AutomationProperties.GetName(box) == label);
        await UntilAsync(() => EnabledBox() != null, "enabled fixture checkbox loaded");
        var check = EnabledBox()!;
        var before = runtime.Settings.Read().Json;
        var attributes = File.GetAttributes(runtime.Paths.Settings);
        try
        {
            File.SetAttributes(runtime.Paths.Settings, attributes | FileAttributes.ReadOnly);
            check.IsChecked = false;
            await UntilAsync(() => check.IsChecked == true, "failed model toggle settled");
            Check(check.IsLoaded && check.IsChecked == true && runtime.Settings.Read().Json == before,
                "Read-only settings restore the visible check and leave enabled and default models intact");
        }
        finally { File.SetAttributes(runtime.Paths.Settings, attributes); }

        async Task ChooseAsync(string id, Action? whileOpen = null)
        {
            Click("SettingsModelDefault");
            await UntilAsync(() => Lookup<RadioButton>(id) is { IsLoaded: true } &&
                Find<Border>("PageDialogSurface").Opacity > .99, "default chooser mounted");
            whileOpen?.Invoke();
            Find<RadioButton>(id).IsChecked = true;
            await UntilAsync(() => Lookup<Border>("PageDialogSurface") == null, "default chooser closed");
        }
        await ChooseAsync("DefaultModelChoiceOpenAIfixtureprivate", () => runtime.SelectProviderModel(Unknown));
        Check(runtime.ActiveConfiguration?.ApiModel == Unknown.Model, "an open picker cannot replace a newer selection");
        await ChooseAsync("DefaultModelChoiceOpenAIgpt4o");
        Check(runtime.ActiveConfiguration?.ApiModel == Fetched.Model, "fresh picker selects the intended model");

        var context = await OpenContextEditorAsync("FetchedEditOpenAIgpt4o");
        context.Text = "42K";
        runtime.SetModelAlias(Fetched, null, context: new(65536));
        Click("ConfirmRenameModel");
        await UntilAsync(() => Find<TextBlock>("ProviderDialogError").IsVisible, "stale edit settled");
        Check(context.IsLoaded && context.Text == "42K" && Find<TextBlock>("ProviderDialogError").IsVisible &&
            runtime.ModelContextOverride(Fetched) == 65536, "stale save retains draft and newer context");
        runtime.SetModelAlias(Fetched, null, context: new(null));
        await DismissModelDialogAsync("CancelRenameModel");
    }

    private async Task<TextBox> OpenContextEditorAsync(string name)
    {
        await UntilAsync(() => Lookup<Button>(name) is { IsEffectivelyVisible: true, Bounds.Width: > 0 }, name);
        Find<Button>(name).BringIntoView();
        Click(name);
        await UntilAsync(() => Lookup<TextBox>("ModelContextWindow") is { IsEffectivelyVisible: true, Bounds.Width: > 0 } &&
            Find<Border>("PageDialogSurface").Opacity > .99, "context field displayed");
        return Find<TextBox>("ModelContextWindow");
    }

    private async Task DismissModelDialogAsync(string name)
    {
        Click(name);
        await UntilAsync(() => Lookup<Border>("PageDialogSurface") == null, name + " closes dialog");
    }

    private async Task SwitchContextAsync(DesktopRuntime runtime, DesktopModelReference model)
    {
        var models = runtime.ReadChatModels(null, webSelector: true).Choices.ToList();
        int index = models.FindIndex(choice => choice.Reference == model);
        Click("ModelButton");
        var menu = await MenuAsync("model menu");
        ClickMenuItem(menu, "ChatModel" + index);
        await UntilAsync(() => !menu.IsAttachedToVisualTree() && Find<TextBlock>("ModelLabel").Text == models[index].Label,
            "selected " + model.Prefixed);
    }

    private async Task AdvancedContextAsync(string label, bool overridden)
    {
        Click("ToolsButton");
        ClickMenuItem(await MenuAsync("chat tools"), "ComposerAdvancedMenu");
        await UntilAsync(() => Lookup<Border>("PageDialogSurface") is { Opacity: > .99, Bounds.Height: > 0 },
            "advanced parameters displayed");
        Check(Find<TextBlock>("AdvancedValue_contextWindow").Text == label &&
            Find<Button>("AdvancedReset_contextWindow").IsVisible == overridden, "chat override state for " + label);
    }

    private async Task CheckRepeatedSheetAsync()
    {
        var layer = Find<ChatDetailSheet>("DetailLayer");
        var old = layer.Open("Thinking", settings: true);
        var model = new object();
        var current = layer.Open("Thinking", model, settings: true);
        int calls = 0;
        old.Expand();
        old.Dismiss(() => calls++);
        Check(!old.IsCurrent && current.IsCurrent && layer.ActiveContent == model && calls == 0,
            "same-title sheet rejects a late action from the previous opening");
        current.Dismiss(() => calls++);
        current.Dismiss(() => calls++);
        await UntilAsync(() => !layer.IsVisible, "detail close completed");
        current.Expand();
        current.Dismiss(() => calls++);
        Check(calls == 1 && !layer.IsVisible && !current.IsCurrent && layer.ActiveContent == null,
            "repeated dismiss completes once and releases its content");
    }

    private async Task CheckBudgetPanelAsync(bool supported)
    {
        Click("ToolsButton");
        var menu = await MenuAsync("chat tools");
        ClickMenuItem(menu, "Chat_thinkingEnabled");
        await UntilAsync(() => !menu.IsAttachedToVisualTree() && Lookup<Control>("Panel_thinkingLevel") is { Bounds.Height: > 0 },
            "thinking effort sheet");
        var toggle = Lookup<ToggleButton>("thinkingBudgetEnabled");
        Check((Lookup<Button>("ThinkingAdvanced")?.IsEffectivelyVisible == true) == supported &&
            (toggle?.IsEffectivelyVisible == true) == supported &&
            (Lookup<Control>("Panel_thinkingBudgetTokens")?.IsEffectivelyVisible == true) == supported,
            supported ? "supported model exposes Advanced and budget controls" : "effort-only model hides Advanced and budget controls");
        if (supported) Check(toggle?.IsChecked == true, "switching models preserves the saved thinking budget");
        Find<Button>("DetailHandle").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        await UntilAsync(() => !Find<Control>("DetailLayer").IsVisible, "thinking panel dismissed");
    }
}
