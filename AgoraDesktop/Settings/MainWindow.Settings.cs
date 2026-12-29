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
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

public partial class MainWindow : IToolSettingsHost, IVoiceSettingsHost, IArchiveHost, IPromptSettingsHost
{
    bool ISettingsSurface.IsCurrent(DesktopSettingsPage page) =>
        !_closingRuntime && !_windowClosed && _settingsNavigation is { IsClosing: false } && _settingsPage == page;
    bool ISettingsSurface.ReducedMotion => ReducedMotion;
    SettingsWrites ISettingsSurface.Writes => _settingsWrites;
    bool ISettingsSurface.Closing => _closingRuntime || _windowClosed;
    bool ISettingsSurface.DialogOpen => _pageDialog != null;
    bool ISettingsSurface.MenuOpen => _moreMenu != null;
    double ISettingsSurface.ClientHeight => ClientSize.Height;
    Task<string?> ISettingsSurface.ShowAsync(WebPageDialog dialog, Control? focus) => OpenPageDialogAsync(dialog, focus);
    Task<bool> ISettingsSurface.ConfirmAsync(string title, string message, string action,
        Func<WebPageDialog, Control, Task<string?>>? present, string cancel) =>
        ConfirmDestructiveActionAsync(title, message, action, cancel, present);
    void ISettingsSurface.Notice(string text) => Notice(text);
    Action? ISettingsSurface.ShowMenu(Control anchor, IEnumerable<WebMenuItem> items, Action? onClosed)
    {
        if (_moreMenu != null) return null;
        OpenMessageMenu(anchor, items, onClosed: onClosed);
        var opened = _moreMenu;
        if (opened == null) return null;
        return () => { if (ReferenceEquals(_moreMenu, opened)) opened.Close(); };
    }

    internal IFiloManager? RemoteServiceManager { get; init; }
    private RemoteSettings? _remoteSettings;
    private void CloseRemoteSettings() => _remoteSettings?.Close();

    private async Task RestoreWebUiAsync()
    {
        try { await _runtime.WebUi.RestoreAsync(); }
        catch (Exception error)
        {
            // WebUI initialization must not prevent the local window opening.
            System.Diagnostics.Trace.TraceWarning("WebUI restore failed ({0}).", error.GetType().Name);
        }
    }

    private DesktopSettingsNavigation? _settingsNavigation;
    private DesktopSettingsPage? _settingsPage;
    private string _managementParent = "";
    private McpSettings? _mcpSettings;
    private ShellSettings? _shellSettings;
    private VoiceSettings? _voiceSettings;
    private VoiceFillerAudio? _fillerAudio;
    private readonly SettingsWrites _settingsWrites = new();
    private VoiceFillerAudio FillerAudio => _fillerAudio ??= new(_runtime.Paths.Root, _settingsWrites);
    private Task PendingSettingsWork => Task.WhenAll(_providerSession.Pending, _settingsWrites.CloseAsync());
    private void StopToolSettings() => _shellSettings?.Close();
    private string _settingsDestination = "";
    private IInputElement? _settingsFocusReturn;
    private InstructionSettings? _instructions;
    private bool InstructionBusy => _instructions?.Busy == true;
    private const string DocumentIcon = RoundedIcons.Description;
    private const string SkillIcon = RoundedIcons.Extension;
    private const string ContentIcon = RoundedIcons.Storage;
    private const string ImportIcon = RoundedIcons.Download;
    private const string ExportIcon = RoundedIcons.Upload;

    private DesktopSettingsShell? _settingsShell;

    private const string ProviderIcon = RoundedIcons.Api;
    private const string ModelIcon = RoundedIcons.Layers;

    internal void ShowSettings() => OpenSection(false);

    private void OpenTasks(object? sender, RoutedEventArgs e)
    {
        if (ClientSize.Width <= 960) CloseDrawer();
        OpenSection(true);
    }

    private void OpenSection(bool tasks, string? initial = null, bool preserveFocus = false)
    {
        if (_settingsNavigation is not null || _pageDialog is not null || _attachmentViewer is not null || _moreMenu is not null) return;
        StopVoiceSession();
        if (!preserveFocus) _settingsFocusReturn = FocusManager?.GetFocusedElement();
        _settingsShell = new DesktopSettingsShell(() => ReducedMotion, CloseSettings, tasks ? [] : SettingsCategories(),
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

    private System.Collections.Generic.IReadOnlyList<DesktopSettingsCategory> SettingsCategories() =>
    [
        new("provider", "Providers", "Services", ProviderIcon, () => NavigateSettings("provider"),
            "API keys, base URL, and provider selection"),
        new("models", "Models", "Services", ModelIcon, () => NavigateSettings("models"),
            "Enable, disable, and configure AI models"),
        new("prompts", "System Prompts", "Responses", PromptGeometry, () => NavigateSettings("prompts"),
            "Create and manage system instructions"),
        new("generation", "Generation", "Responses", GenerationSettingsIcon, () => NavigateSettings("generation"),
            "LLM parameters"),
        new("context", "Context", "Responses", RoundedIcons.Memory, () => NavigateSettings("context"),
            "Context management"),
        new("titlegen", "Title Generation", "Responses", RoundedIcons.Edit, () => NavigateSettings("titlegen"),
            "Auto-generate conversation titles"),
        new("notifications", "Notifications", "Responses", RoundedIcons.Notifications, () => NavigateSettings("notifications"),
            "Local chats and tasks"),
        new("transcription", "Image Transcription", "Multimodal", ImageSearchPath, () => NavigateSettings("transcription"),
            "Use a vision model to describe images for non-vision models"),
        new("imagegen", "Image Generation", "Multimodal", AddPhotoAlternateIcon, () => NavigateSettings("imagegen"),
            "Generate images from a text prompt"),
        new("voice", "Voice", "Multimodal", SettingsSymbols.Voice, () => NavigateSettings("voice"),
            "Speech input and read aloud"),
        new("websearch", "Web Search", "Tools", RoundedIcons.Language, () => NavigateSettings("websearch"),
            "Configure web search tool for all providers"),
        new("search", "Conversation Search", "Tools", RoundedIcons.Search, () => NavigateSettings("search"),
            "Access to conversation history and search method"),
        new("shell", "Shell", "Tools", RoundedIcons.Terminal, () => NavigateSettings("shell"),
            "Remote shell command execution"),
        new("mcp", "MCP", "Tools", WebChatIcons.Mcp, () => NavigateSettings("mcp"),
            "Connect external tool servers"),
        new("automation", "Automation", "Tools", RoundedIcons.Repeat, () => NavigateSettings("automation"),
            "Tasks, loops, and scheduling precision"),
        new("plan", "Plan", "Tools", PlanChecklistPath, () => NavigateSettings("plan"),
            "Manage the conversation goal and checklist"),
        new("subagent", "Subagents", "Tools", AgentTree, () => NavigateSettings("subagent"),
            "Delegate work to isolated conversations"),
        new("interaction", "Interaction", "Tools", RoundedIcons.QuestionAnswer, () => NavigateSettings("interaction"),
            "Questions the assistant asks you"),
        new("proxy", "Proxy", "Network", ProxyIcons.Lan, () => NavigateSettings("proxy"),
            "Route network traffic through an HTTP or SOCKS proxy"),
        new("webui", "WebUI", "Network", SettingsSymbols.Web, () => NavigateSettings("webui"),
            "Control Agora from a browser"),
        new("remote", "Remote", "Devices", ShellDeviceIcons.Devices, () => NavigateSettings("remote"),
            "Manage Filo and connect to desktop sessions"),
        new("sync", "Device Sync", "Devices", SettingsSymbols.SyncDesktop, () => NavigateSettings("sync"),
            "Share selected chats between your devices"),
        new("memory", "Memory", "Memory & Data", DocumentIcon, () => NavigateSettings("memory"),
            "Active memory and saved files"),
        new("skills", "Skills", "Memory & Data", SkillIcon, () => NavigateSettings("skills"),
            "Saved instruction files available to the model"),
        new("data", "Data Control", "Memory & Data", ContentIcon, () => NavigateSettings("data"),
            "Export or import your data"),
        new("usage", "Usage", "Memory & Data", SettingsSymbols.BarChart, () => NavigateSettings("usage"),
            "Token and request activity"),
        new("appearance", "Appearance", "Appearance & Language", RoundedIcons.Palette, () => NavigateSettings("appearance"),
            "Theme, color scheme, and dynamic color"),
        new("language", "Language", "Appearance & Language", RoundedIcons.Translate, () => NavigateSettings("language"),
            "Change the app display language"),
        new("about", "About", "About", RoundedIcons.Info, () => NavigateSettings("about"),
            "App info, links, and rate the app")
    ];

    private void ShowSettingsOverview()
    {
        if (_settingsShell is null || _settingsNavigation is not { IsClosing: false } || _archiveActivity.Busy || InstructionBusy) return;
        _settingsWrites.FlushEdits();
        if (_settingsDestination == "sync") ClearPeerSettings();
        CloseRemoteSettings();
        _providerSession.Detach();
        _instructions = null;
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
        Dispatcher.UIThread.Post(RestoreSettingsFocus, DispatcherPriority.Loaded);
    }

    private void RestoreSettingsFocus()
    {
        if (_settingsShell is null || _settingsPage is null || ActiveOverlay != _settingsShell ||
            _settingsShell.IsKeyboardFocusWithin) return;
        if (_settingsPage.Back.IsVisible) _settingsPage.Back.Focus();
        else _settingsShell.FocusCategory();
    }

    private SettingsDocumentation Documentation => new(_runtime.Settings.Documentation, this);

    private void NavigateSettings(string destination)
    {
        if (_settingsNavigation is not { IsClosing: false } || _archiveActivity.Busy || InstructionBusy || destination == _settingsDestination) return;
        if (GuardSettingsNavigation(() => NavigateSettings(destination))) return;
        _settingsWrites.FlushEdits();
        bool returningToMcp = _settingsDestination == "management-editor" && _managementParent == "mcp";
        if (_settingsDestination == "sync" && destination != "sync") ClearPeerSettings();
        CloseRemoteSettings();
        _providerSession.Detach();
        _instructions = null;
        _settingsDestination = destination;
        _settingsShell?.Select(destination);
        string heading = destination == "tasks" ? "Tasks" : SettingsCategories().First(item => item.Key == destination).Title;
        _settingsPage = new DesktopSettingsPage(UiText.Get(heading), BackFromSettingsCategory, () => ReducedMotion,
            contentWidth: _settingsShell?.ContentWidth ?? 840)
            { TwoPane = _settingsShell?.IsWide == true, ScrollKey = destination };
        if (destination == "provider") _providerSession.Catalog.Open(_settingsPage);
        else if (destination == "models") _providerSession.Models.Open(_settingsPage);
        else if (destination == "transcription") new ImageSettings(_runtime, _runtime.Settings.Images, this, _settingsPage).RenderTranscription();
        else if (destination == "websearch") new WebSearchSettings(_runtime.SearchConfiguration, this, _settingsPage).Render();
        else if (destination == "imagegen") new ImageSettings(_runtime, _runtime.Settings.Images, this, _settingsPage).RenderGeneration();
        else if (destination == "plan") new AgentSettings(_runtime, _runtime.Settings.Agents, this, RefreshToolsRow).RenderPlan(_settingsPage);
        else if (destination == "subagent") new AgentSettings(_runtime, _runtime.Settings.Agents, this, RefreshToolsRow).RenderSubagents(_settingsPage);
        else if (destination == "shell") (_shellSettings ??= new(_runtime.ShellDevices, this)).Open(_settingsPage);
        else if (destination == "titlegen") new TitleSettings(_runtime, _runtime.Settings.Titles, this, _settingsPage).Render();
        else if (destination == "automation") new AutomationSettings(_runtime.Settings.Automation, this).Render(_settingsPage);
        else if (destination == "notifications") RenderNotifications();
        else if (destination == "tasks") RenderTasks();
        else if (destination == "mcp") (_mcpSettings ??= new(_runtime.McpServers, _runtime.Mcp, this)).Open(_settingsPage, !returningToMcp);
        else if (destination == "appearance") new AppearanceSettings(_runtime, this, _settingsPage, () => ApplyAppearance()).Render();
        else if (destination == "language") new LanguageSettings(_runtime.Settings.Language, this, _settingsPage, RebuildLanguagePage).Render();
        else if (destination == "about") new AboutSettings(_runtime, _runtime.Settings.AutoUpdate, _runtime.Settings.Documentation, this, _settingsPage).Render();
        else if (destination == "interaction") new InteractionSettings(_runtime.Settings.AskUser, _runtime.Settings.QuestionTimeout, this, _settingsPage, _runtime.QuestionTimeoutMinutes).Render();
        else if (destination == "prompts") new PromptSettings(_runtime, _runtime.Settings.ReadActivePromptId, this, _settingsPage).Render();
        else if (destination == "context") new ContextSettings(_runtime, this, _settingsPage).Render();
        else if (destination == "generation") new GenerationSettings(_runtime, _runtime.Settings.Images, _runtime.Settings.ReplayReasoning, this, _settingsPage).Render();
        else if (destination is "memory" or "skills")
        {
            bool skills = destination == "skills";
            _instructions = new(_settingsPage, skills, skills ? _runtime.Skills : _runtime.Memories,
                _runtime.ActiveMemory, _runtime.Settings.Instructions, this, _settingsWrites);
            _ = _instructions.OpenAsync();
        }
        else if (destination == "voice")
            (_voiceSettings ??= new(_runtime, _runtime, _runtime.Settings.Voice, this, FillerAudio)).Open(_settingsPage);
        else if (destination == "search") new ConversationSearchSettings(_runtime.Settings.ConversationSearch, this, _settingsPage).Render();
        else if (destination == "proxy") new ProxySettings(_runtime.NetworkProxy, this, _settingsPage).Render();
        else if (destination == "webui") new WebUiSettings(_runtime.WebUi, this).Render(_settingsPage);
        else if (destination == "sync") RenderPeerSync(_settingsPage);
        else if (destination == "remote")
            (_remoteSettings ??= new RemoteSettings(RemoteServiceManager ?? new FiloManager(_runtime), this)).Open(_settingsPage);
        else if (destination == "usage") new UsageSettings(_runtime.Usage, _runtime.ReadModelNames, this).Render(_settingsPage);
        else RenderDataSettings();
        Documentation.Attach(_settingsPage, destination switch
        {
            "models" or "generation" or "context" or "transcription" or "automation" or "skills" or "appearance" or "memory" => destination,
            "data" => "import-export", "titlegen" => "title-generation", "imagegen" => "image-generation",
            "websearch" => "web-search", "proxy" or "search" => destination, _ => null
        });
        _settingsNavigation.Navigate(_settingsPage, RestoreSettingsFocus);
    }

    private bool GuardSettingsNavigation(Action leave) => _voiceSettings?.GuardNavigation(leave) == true
        || _mcpSettings?.GuardNavigation(leave) == true || _shellSettings?.GuardNavigation(leave) == true;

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
        _voiceSettings!.Open(_settingsPage);
        _settingsNavigation.Navigate(_settingsPage, RestoreSettingsFocus);
    }

    void IVoiceSettingsHost.VoiceChanged()
    {
        if (!_closingRuntime && !_windowClosed) RefreshVoiceControls();
    }

    void IToolSettingsHost.ShowEditor(DesktopSettingsPage page, string category, bool document)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _managementParent = category;
        _settingsDestination = "management-editor";
        _settingsPage = page;
        if (document) Documentation.Attach(page, category);
        _settingsNavigation.Navigate(page, RestoreSettingsFocus);
    }

    void IPromptSettingsHost.ShowPromptEditor(DesktopSettingsPage page)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = "prompt-editor";
        _settingsPage = page;
        Documentation.Attach(page, "system-prompts");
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
        if (navigation is not { IsClosing: false } || shell is null || _archiveActivity.Busy || InstructionBusy) return;
        if (GuardSettingsNavigation(CloseSettings)) return;
        _settingsWrites.FlushEdits();
        // Keep the visual tree for the fade only. The confirmed close ends
        // the page's authority before cancellation or focus can re-enter it.
        _settingsPage = null;
        shell.IsHitTestVisible = false;
        navigation.Close();
        if (_settingsDestination == "sync") ClearPeerSettings();
        CloseRemoteSettings();
        _providerSession.Detach();
        _instructions = null;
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

    void IProviderSettingsHost.ShowProviderPage(DesktopSettingsPage page, bool editing, bool restoreFocus)
    {
        if (_settingsNavigation is not { IsClosing: false } || _closingRuntime || _windowClosed) return;
        _settingsDestination = editing ? "provider-editor" : "provider-add";
        _settingsPage = page;
        if (editing) Documentation.Attach(page, "provider");
        _settingsNavigation.Navigate(page, restoreFocus ? RestoreSettingsFocus : null);
    }

    void IProviderSettingsHost.ReturnToProviders() => NavigateSettings("provider");

    private readonly ArchiveActivity _archiveActivity = new();
    private ArchiveTransfer? _archives;
    private ArchiveTransfer Archives => _archives ??= new(_runtime, _archiveActivity, this, _runtime.Paths.Root, StorageProvider);
    internal Task ImportArchiveDialogAsync(string path) => Archives.ImportArchiveDialogAsync(path);

    async Task IArchiveHost.ImportedAsync(bool resetSelection, bool applyAppearance)
    {
        if (resetSelection) SelectConversation(null);
        if (applyAppearance) ApplyAppearance();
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
    Task IArchiveHost.DeleteAsync(Agora.Storage.StoredConversation chat) => DeleteChatAndDraftsAsync(chat);
    Task IArchiveHost.ReloadAsync() => ReloadAsync();

    private void RenderDataSettings()
    {
        if (_settingsPage is null || _settingsDestination != "data") return;
        string? focused = (FocusManager?.GetFocusedElement() as Control)?.Name;
        var page = _settingsPage;
        var body = page.Body;
        body.Children.Clear();
        body.Children.Add(DesktopSettingsPage.Group("Data Control",
            DesktopSettingsPage.Row("SettingsImport", UiText.Get("Import Data"), UiText.Get("Restore from a previous .agora export file."), ImportIcon, async () => await Archives.ImportArchivePickerAsync(page)),
            DesktopSettingsPage.Row("SettingsExport", UiText.Get("Export Data"), UiText.Get("Save conversations, memories, prompts, and settings to a file."), ExportIcon, async () => await Archives.ExportArchivePickerAsync(page)),
            DesktopSettingsPage.Row("SettingsStorage", UiText.Get("Storage"), UiText.Get("See what uses space and clean up conversations"),
                ContentIcon, () => OpenStorageSettings(page))));
        body.Children.Add(DesktopSettingsPage.Group("Third-Party Import",
            DesktopSettingsPage.Row("SettingsImportChatGPT", UiText.Get("Import from ChatGPT"), UiText.Get("Import conversations from a ChatGPT export .zip file."),
                ImportIcon, async () => await Archives.PickExternalHistoryAsync(page, false)),
            DesktopSettingsPage.Row("SettingsImportClaude", UiText.Get("Import from Claude"), UiText.Get("Import conversations from a Claude export .zip file."),
                ImportIcon, async () => await Archives.PickExternalHistoryAsync(page, true))));
        body.Children.Add(new BackupSettingsSection(_runtime.ReadBackupOptions, _runtime.ConfigureBackup,
            _archiveActivity, () => !_windowClosed && !_closingRuntime && _settingsPage == page &&
                _settingsDestination == "data" && _pageDialog == null,
            (anchor, entries) => OpenMessageMenu(anchor, entries), OpenPageDialogAsync, ReducedMotion));
        if (focused is not null) page.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focused)?.Focus();
    }
}
