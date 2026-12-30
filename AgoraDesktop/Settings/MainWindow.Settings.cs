using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution.FiloManagement;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow : IProviderSettingsHost, IToolSettingsHost, IVoiceSettingsHost, IArchiveHost, IPromptSettingsHost
{
    bool ISettingsSurface.IsCurrent(DesktopSettingsPage page) =>
        !_closingRuntime && !_windowClosed && _settingsNavigation is { IsClosing: false } && _settingsPage == page;
    bool ISettingsSurface.ReducedMotion => ReducedMotion;
    SettingsWrites ISettingsSurface.Writes => _settingsWrites;
    bool ISettingsSurface.Closing => _closingRuntime || _windowClosed;
    bool ISettingsSurface.DialogOpen => _dialogs.Current != null;
    bool ISettingsSurface.MenuOpen => _moreMenu != null;
    double ISettingsSurface.ClientHeight => ClientSize.Height;
    Task<string?> ISettingsSurface.ShowAsync(MaterialPageDialog dialog, Control? focus) => _dialogs.OpenAsync(dialog, focus);
    Task<bool> ISettingsSurface.ConfirmAsync(string title, string message, string action,
        Func<MaterialPageDialog, Control, Task<string?>>? present, string cancel) =>
        SettingsConfirmation.Destructive(ReducedMotion, title, message, action, cancel).ShowAsync(present ?? _dialogs.OpenAsync);
    void ISettingsSurface.Notice(string text) => Notice(text);
    Action? ISettingsSurface.ShowMenu(Control anchor, IEnumerable<MaterialMenuItem> items, Action? onClosed)
    {
        if (_moreMenu != null) return null;
        OpenMessageMenu(anchor, items, onClosed: onClosed);
        var opened = _moreMenu;
        if (opened == null) return null;
        return () => { if (ReferenceEquals(_moreMenu, opened)) opened.Close(); };
    }

    internal IFiloManager? RemoteServiceManager { get; init; }

    private async Task RestoreWebUiAsync()
    {
        try { await _remoteServices.WebUi.RestoreAsync(); }
        catch (Exception error)
        {
            // WebUI initialization must not prevent the local window opening.
            System.Diagnostics.Trace.TraceWarning("WebUI restore failed ({0}).", error.GetType().Name);
        }
    }

    private DesktopSettingsNavigation? _settingsNavigation;
    private DesktopSettingsPage? _settingsPage;
    private string _managementParent = "";
    private readonly SettingsWrites _settingsWrites = new();
    private Task PendingSettingsWork => Task.WhenAll(_providerSession.Pending, _settingsWrites.CloseAsync());
    private void StopSettings()
    {
        _settingsNavigation?.Close();
        _panels.CloseShell();
    }
    private string _settingsDestination = "";
    private IInputElement? _settingsFocusReturn;
    private DesktopSettingsShell? _settingsShell;

    internal void ShowSettings() => OpenSection(false);

    private void OpenTasks(object? sender, RoutedEventArgs e)
    {
        if (ClientSize.Width <= 960) CloseDrawer();
        OpenSection(true);
    }

    private void OpenSection(bool tasks, string? initial = null, bool preserveFocus = false)
    {
        if (_closingRuntime || _windowClosed || _settingsNavigation is not null || _dialogs.Current is not null || _media.Viewer is not null || _moreMenu is not null) return;
        _voice.Stop();
        if (!preserveFocus) _settingsFocusReturn = FocusManager?.GetFocusedElement();
        _settingsShell = new DesktopSettingsShell(() => ReducedMotion, CloseSettings, NavigateSettings, tasks,
            ClientSize.Width, SettingsLayoutChanged) { ZIndex = 15 };
        _settingsNavigation = _settingsShell.Navigation;
        Grid.SetRow(_settingsShell, 1);
        UpdateOverlayInput();
        if (!ReducedMotion) _settingsShell.Opacity = 0;
        Shell.Children.Add(_settingsShell);
        if (initial is not null) NavigateSettings(initial);
        else if (tasks) NavigateSettings("tasks");
        else if (_settingsShell.IsWide)
        {
            NavigateSettings("provider");
            _settingsShell.BackButton.Focus();
        }
        else ShowSettingsOverview();
        FadeSettingsShell(_settingsShell, 0, 1);
    }

    private void ShowSettingsOverview()
    {
        if (_settingsShell is null || _settingsNavigation is not { IsClosing: false } || _dataSettings.Activity.Busy || _panels.InstructionBusy) return;
        _settingsWrites.FlushEdits();
        if (_settingsDestination == "sync") _peerNavigation.ClearPage();
        _panels.CloseRemote();
        _providerSession.Detach();
        _panels.ClearInstructions();
        _settingsDestination = "overview";
        _settingsPage = _settingsShell.Overview;
        _settingsShell.Navigation.Navigate(_settingsPage);
    }

    private void BackFromSettingsCategory()
    {
        if (_settingsDestination == "tasks") CloseSettings();
        else if (_settingsShell?.IsWide == false) ShowSettingsOverview();
        else CloseSettings();
    }

    private void SettingsLayoutChanged(bool wide)
    {
        if (_settingsShell is null || _settingsPage is null) return;
        if (_settingsDestination == "overview")
        {
            if (wide) NavigateSettings("provider");
        }
        else if (!_settingsDestination.StartsWith("voice-", StringComparison.Ordinal) && _settingsDestination is not ("provider-add" or "provider-editor" or "prompt-editor" or "management-editor" or "storage"))
        {
            // Keep the actual page, including unsaved fields and scroll position.
            _settingsPage.TwoPane = wide;
        }
        // Hiding the pane or its back button can drop focus during layout.
        var shell = _settingsShell;
        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsShell == shell && !shell.Navigation.IsClosing) RestoreSettingsFocus();
        }, DispatcherPriority.Loaded);
    }

    private void RestoreSettingsFocus()
    {
        if (_settingsShell is null || _settingsPage is null || ActiveOverlay != _settingsShell ||
            _settingsShell.IsKeyboardFocusWithin) return;
        if (_settingsPage.Back.IsVisible) _settingsPage.Back.Focus();
        else _settingsShell.FocusCategory();
    }

    private void NavigateSettings(string destination)
    {
        if (_settingsNavigation is not { IsClosing: false } || _dataSettings.Activity.Busy || _panels.InstructionBusy || destination == _settingsDestination) return;
        if (GuardSettingsNavigation(() => NavigateSettings(destination))) return;
        _settingsWrites.FlushEdits();
        bool returningToMcp = _settingsDestination == "management-editor" && _managementParent == "mcp";
        if (_settingsDestination == "sync" && destination != "sync") _peerNavigation.ClearPage();
        _panels.CloseRemote();
        _providerSession.Detach();
        _panels.ClearInstructions();
        _settingsDestination = destination;
        _settingsShell?.Select(destination);
        var category = destination == "tasks" ? null : DesktopSettingsCategory.Get(destination);
        _settingsPage = new DesktopSettingsPage(UiText.Get(category?.Title ?? "Tasks"), BackFromSettingsCategory, () => ReducedMotion,
            contentWidth: _settingsShell?.ContentWidth ?? 840)
            { TwoPane = _settingsShell?.IsWide == true, ScrollKey = destination };
        if (destination == "provider") _providerSession.Catalog.Open(_settingsPage);
        else if (destination == "models") _providerSession.Models.Open(_settingsPage);
        else if (destination == "notifications") RenderNotifications();
        else if (destination == "tasks") _taskNavigation.Render();
        else if (destination == "sync") _peerNavigation.Session.Render(_settingsPage);
        else if (destination == "data") _dataSettings.Render(_settingsPage);
        else _panels.Open(destination, _settingsPage, returningToMcp);
        _panels.Documentation.Attach(_settingsPage, category?.Documentation);
        _settingsNavigation.Navigate(_settingsPage, RestoreSettingsFocus);
    }

    private bool GuardSettingsNavigation(Action leave) => _settingsPage?.Draft?.GuardNavigation(leave) == true
        || _panels.GuardNavigation(leave);

    DesktopSettingsPage IVoiceSettingsHost.VoiceSection(string key, string title, Action back)
    {
        var page = new DesktopSettingsPage(UiText.Get(title), back, () => ReducedMotion) { ScrollKey = "voice-" + key };
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return page;
        _settingsDestination = "voice-" + key;
        _settingsPage = page;
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
        return page;
    }

    void IVoiceSettingsHost.VoiceOverview()
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = "voice";
        _settingsPage = new DesktopSettingsPage(UiText.Get("Voice"), BackFromSettingsCategory, () => ReducedMotion)
            { TwoPane = _settingsShell?.IsWide == true, ScrollKey = "voice" };
        _panels.Open("voice", _settingsPage);
        _settingsNavigation.Navigate(_settingsPage, RestoreSettingsFocus);
    }

    void IVoiceSettingsHost.VoiceChanged()
    {
        if (!_closingRuntime && !_windowClosed) _voice.Refresh();
    }

    void IToolSettingsHost.ShowEditor(DesktopSettingsPage page, string category, bool document)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _managementParent = category;
        _settingsDestination = "management-editor";
        _settingsPage = page;
        if (document) _panels.Documentation.Attach(page, category);
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
    }

    void IPromptSettingsHost.ShowPromptEditor(DesktopSettingsPage page)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = "prompt-editor";
        _settingsPage = page;
        _panels.Documentation.Attach(page, "system-prompts");
        _settingsNavigation.Navigate(page);
    }

    void IPromptSettingsHost.ReturnToPrompts() => NavigateSettings("prompts");
    void IPromptSettingsHost.InstructionsChanged()
    {
        if (!_closingRuntime && !_windowClosed) RefreshContextUsage();
    }

    void IToolSettingsHost.ReturnToCategory(string category) => NavigateSettings(category);
    void IToolSettingsHost.ToolsChanged()
    {
        if (!_windowClosed && !_closingRuntime) RefreshContextUsage();
    }

    private void UnmountSettings(DesktopSettingsShell shell)
    {
        Shell.Children.Remove(shell);
        _settingsNavigation = null;
        _settingsShell = null;
        _settingsPage = null;
        _settingsDestination = "";
    }

    private void CloseSettings()
    {
        var navigation = _settingsNavigation;
        var shell = _settingsShell;
        if (navigation is not { IsClosing: false } || shell is null || _dataSettings.Activity.Busy || _panels.InstructionBusy) return;
        if (GuardSettingsNavigation(CloseSettings)) return;
        _settingsWrites.FlushEdits();
        // Keep the visual tree for the fade only. The confirmed close ends
        // the page's authority before cancellation or focus can re-enter it.
        _settingsPage = null;
        shell.IsHitTestVisible = false;
        navigation.Close();
        if (_settingsDestination == "sync") _peerNavigation.ClearPage();
        _panels.CloseRemote();
        _providerSession.Detach();
        _panels.ClearInstructions();
        FadeSettingsShell(shell, 1, 0, () =>
        {
            if (!ReferenceEquals(_settingsNavigation, navigation)) return;
            UnmountSettings(shell);
            UpdateDrawer();
            _settingsFocusReturn?.Focus();
            ClearVisibleNotification();
        });
    }

    /// <summary>Fades the whole settings surface in or out on the Material curve.</summary>
    private void FadeSettingsShell(DesktopSettingsShell shell, double from, double to, Action? done = null)
    {
        if (ReducedMotion) { shell.Opacity = to; done?.Invoke(); return; }
        shell.Opacity = from;
        var ease = MotionClock.Standard;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        FrameTimer? timer = null;
        timer = new FrameTimer(this, () =>
        {
            if (!ReferenceEquals(_settingsShell, shell) || to > from && shell.Navigation.IsClosing)
            {
                timer!.Stop();
                return;
            }
            double progress = (System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency / 0.25;
            if (progress >= 1)
            {
                shell.Opacity = to;
                timer!.Stop();
                done?.Invoke();
                return;
            }
            shell.Opacity = from + (to - from) * ease.Ease(progress);
        });
        timer.Start();
    }

    void IProviderSettingsHost.ModelsChanged(string? previous, string? current) =>
        _models.ProviderModelsChanged(previous, current, _graph?.Conversation.ModelId);

    void IProviderSettingsHost.ShowProviderPage(DesktopSettingsPage page, bool editing, bool restoreFocus)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = editing ? "provider-editor" : "provider-add";
        _settingsPage = page;
        if (editing) _panels.Documentation.Attach(page, "provider");
        _settingsNavigation.Navigate(page, restoreFocus ? RestoreSettingsFocus : null);
    }

    void IProviderSettingsHost.ReturnToProviders() => NavigateSettings("provider");

    internal Task ImportArchiveDialogAsync(string path) => _dataSettings.ImportArchiveDialogAsync(path);

    async Task IArchiveHost.ImportedAsync(bool resetSelection, bool applyAppearance)
    {
        if (resetSelection) SelectConversation(null);
        if (applyAppearance) _appearance.Apply();
        await ReloadAsync();
    }

    void IArchiveHost.ShowStorage(DesktopSettingsPage page)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = "storage";
        _settingsPage = page;
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
    }

    void IArchiveHost.ReturnToData() => NavigateSettings("data");
    Task IArchiveHost.DeleteAsync(Agora.Storage.StoredConversation chat) => _chatDialogs.Commands.DeleteAsync(chat);
    Task IArchiveHost.ReloadAsync() => ReloadAsync();

}
