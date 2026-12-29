using System;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AgoraDesktop;

public partial class MainWindow
{
    private DesktopSettingsNavigation? _settingsNavigation;
    private DesktopSettingsPage? _settingsPage;
    private string _settingsDestination = "";
    private IInputElement? _settingsFocusReturn;
    private bool _backupPicking;
    private TextBlock? _backupError;
    private string? _backupUiError;
    private bool _instructionOperation;
    private long _instructionLoadEpoch;
    private const string DocumentIcon = RoundedIcons.Description;
    private const string SkillIcon = RoundedIcons.Extension;
    private const string BackupIcon = RoundedIcons.Schedule;
    private const string BackupPeriodIcon = RoundedIcons.Timer;
    private const string FolderIcon = RoundedIcons.Folder;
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

    private void OpenSection(bool tasks, string? initial = null)
    {
        if (_settingsNavigation is not null || _pageDialog is not null || _attachmentViewer is not null || _moreMenu is not null) return;
        StopVoiceSession();
        _settingsFocusReturn = FocusManager?.GetFocusedElement();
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
        new("context", "Context", "Responses", ContextSettingsIcon, () => NavigateSettings("context"),
            "Context management"),
        new("titlegen", "Title Generation", "Responses", RoundedIcons.Edit, () => NavigateSettings("titlegen"),
            "Auto-generate conversation titles"),
        new("notifications", "Notifications", "Responses", NotificationIcon, () => NavigateSettings("notifications"),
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
        new("appearance", "Appearance", "Appearance & Language", AppearanceIcon, () => NavigateSettings("appearance"),
            "Theme, color scheme, and dynamic color"),
        new("language", "Language", "Appearance & Language", RoundedIcons.Translate, () => NavigateSettings("language"),
            "Change the app display language"),
        new("about", "About", "About", RoundedIcons.Info, () => NavigateSettings("about"),
            "App info, links, and rate the app")
    ];

    private void ShowSettingsOverview()
    {
        if (_settingsShell is null || _backupPicking || _instructionOperation) return;
        if (_settingsDestination == "sync") ClearPeerSettings();
        CloseRemoteSettings();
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

    private void NavigateSettings(string destination)
    {
        if (_settingsNavigation is null || _backupPicking || _instructionOperation || destination == _settingsDestination) return;
        if (GuardVoiceNavigation(() => NavigateSettings(destination)) || GuardMcpNavigation(() => NavigateSettings(destination)) || GuardShellNavigation(() => NavigateSettings(destination))) return;
        bool returningToMcp = _settingsDestination == "management-editor" && _managementParent == "mcp";
        if (_settingsDestination == "sync" && destination != "sync") ClearPeerSettings();
        CloseRemoteSettings();
        _providerEditor?.Detach();
        _providerEditor = null;
        _settingsDestination = destination;
        _settingsShell?.Select(destination);
        string heading = destination == "tasks" ? "Tasks" : SettingsCategories().First(item => item.Key == destination).Title;
        _settingsPage = new DesktopSettingsPage(UiText.Get(heading), BackFromSettingsCategory, () => ReducedMotion,
            contentWidth: _settingsShell?.ContentWidth ?? 840)
            { TwoPane = _settingsShell?.IsWide == true, ScrollKey = destination };
        if (destination is "provider" or "models") RenderProviderSettings();
        else if (destination == "transcription") RenderTranscriptionSettings();
        else if (destination == "websearch") RenderWebSearch(_settingsPage);
        else if (destination == "imagegen") RenderImageGenerationSettings();
        else if (destination == "plan") RenderPlanSettings(_settingsPage);
        else if (destination == "subagent") RenderSubagentSettings(_settingsPage);
        else if (destination == "shell") RenderShellAccess();
        else if (destination == "titlegen") RenderTitleSettings();
        else if (destination == "automation") RenderAutomationSettings();
        else if (destination == "notifications") RenderNotifications();
        else if (destination == "tasks") RenderTasks();
        else if (destination == "mcp") OpenMcpSettings(_settingsPage, !returningToMcp);
        else if (destination == "appearance") RenderAppearanceSettings();
        else if (destination == "language") RenderLanguageSettings(_settingsPage);
        else if (destination == "about") RenderAboutSettings(_settingsPage);
        else if (destination == "interaction") RenderInteractionSettings(_settingsPage);
        else if (destination == "prompts") RenderPromptSettings();
        else if (destination == "context") RenderContextSettings();
        else if (destination == "generation") RenderGenerationSettings();
        else if (destination is "memory" or "skills") _ = RenderInstructionSettingsAsync(destination == "skills");
        else if (destination == "voice") RenderVoiceSettings(_settingsPage);
        else if (destination == "search") RenderConversationSearchSettings(_settingsPage);
        else if (destination == "proxy") RenderProxySettings(_settingsPage);
        else if (destination == "webui") RenderWebUiSettings(_settingsPage);
        else if (destination == "sync") RenderPeerSync(_settingsPage);
        else if (destination == "remote") OpenRemoteSettings(_settingsPage);
        else if (destination == "usage") RenderUsageSettings(_settingsPage);
        else RenderDataSettings();
        AddDocumentation(_settingsPage, destination switch
        {
            "models" or "generation" or "context" or "transcription" or "automation" or "skills" or "appearance" or "memory" => destination,
            "data" => "import-export", "titlegen" => "title-generation", "imagegen" => "image-generation",
            "websearch" => "web-search", _ => null
        });
        _settingsNavigation.Navigate(_settingsPage, RestoreSettingsFocus);
    }

    private void CloseSettings()
    {
        var navigation = _settingsNavigation;
        var shell = _settingsShell;
        if (navigation is null || shell is null || _backupPicking || _instructionOperation) return;
        if (GuardVoiceNavigation(CloseSettings) || GuardMcpNavigation(CloseSettings) || GuardShellNavigation(CloseSettings)) return;
        if (_settingsDestination == "sync") ClearPeerSettings();
        CloseRemoteSettings();
        navigation.Cancel();
        _providerEditor?.Detach();
        _providerEditor = null;
        FadeSettingsShell(shell, 1, 0, () =>
        {
            if (!ReferenceEquals(_settingsNavigation, navigation)) return;
            Shell.Children.Remove(shell); _settingsNavigation = null; _settingsShell = null; _settingsPage = null; _settingsDestination = "";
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

    private void RenderProviderSettings()
    {
        if (_settingsDestination == "models") RenderModelsSettings();
        else RenderProvidersSettings();
    }

    private static string SafeName(string value) => new(value.Where(char.IsLetterOrDigit).ToArray());

    private void RenderDataSettings()
    {
        if (_settingsPage is null || _settingsDestination != "data") return;
        string? focused = (FocusManager?.GetFocusedElement() as Control)?.Name;
        var body = _settingsPage.Body;
        body.Children.Clear();
        body.Children.Add(DesktopSettingsPage.Group("Data Control",
            DesktopSettingsPage.Row("SettingsImport", UiText.Get("Import Data"), UiText.Get("Restore from a previous .agora export file."), ImportIcon, async () => await ImportArchivePickerAsync()),
            DesktopSettingsPage.Row("SettingsExport", UiText.Get("Export Data"), UiText.Get("Save conversations, memories, prompts, and settings to a file."), ExportIcon, async () => await ExportArchivePickerAsync()),
            DesktopSettingsPage.Row("SettingsStorage", UiText.Get("Storage"), UiText.Get("See what uses space and clean up conversations"),
                ContentIcon, OpenStorageSettings)));
        body.Children.Add(DesktopSettingsPage.Group("Third-Party Import",
            DesktopSettingsPage.Row("SettingsImportChatGPT", UiText.Get("Import from ChatGPT"), UiText.Get("Import conversations from a ChatGPT export .zip file."),
                ImportIcon, async () => await PickExternalHistoryAsync(false)),
            DesktopSettingsPage.Row("SettingsImportClaude", UiText.Get("Import from Claude"), UiText.Get("Import conversations from a Claude export .zip file."),
                ImportIcon, async () => await PickExternalHistoryAsync(true))));
        var options = _runtime.ReadBackupOptions();
        var enabled = DesktopSettingsPage.SwitchAsync("SettingsBackupEnabled", "Auto Backup",
            "Automatically export data on a schedule", BackupIcon, () => _runtime.ReadBackupOptions().Enabled, ToggleBackupAsync);
        var rows = new System.Collections.Generic.List<Button> { enabled };
        if (options.Enabled)
        {
            Button? period = null;
            period = DesktopSettingsPage.Row("SettingsBackupPeriod", UiText.Get("Backup Frequency"), BackupPeriodLabel(options.PeriodHours), BackupPeriodIcon, () =>
                OpenMessageMenu(period!, new[] { 24, 72, 120, 168, 720 }.Select(hours => new WebMenuItem("BackupPeriod" + hours,
                    BackupPeriodLabel(hours), "", () => ApplyBackup(_runtime.ReadBackupOptions() with { PeriodHours = hours }),
                    Selected: hours == options.PeriodHours))));
            rows.Add(period);
            var selection = options.Categories ?? new(true, true, true, true);
            string[] names = [UiText.Get("Conversations"), UiText.Get("Memories and Skills"), UiText.Get("System Prompts"), UiText.Get("Settings")];
            bool[] flags = [selection.Conversations, selection.Memories, selection.SystemPrompts, selection.Settings];
            rows.Add(DesktopSettingsPage.Row("SettingsBackupContent", UiText.Get("Backup Content"), flags.All(value => value) ? UiText.Get("Choose what to back up")
                : string.Join(", ", names.Where((_, i) => flags[i]).Select(UiText.Get)), RoundedIcons.Topic, async () => await BackupCategoriesAsync()));
            rows.Add(DesktopSettingsPage.Row("SettingsBackupDirectory", UiText.Get("Backup Location"), options.Directory ?? UiText.Get("Select a folder"), FolderIcon,
                async () => await ChooseBackupFolderAsync(false)));
            rows.Add(DesktopSettingsPage.Switch("SettingsBackupDeleteOld", "Delete Old Backups",
                "Keep the newest automatic backups. Delete extra copies after a complete backup.", RoundedIcons.Delete,
                () => _runtime.ReadBackupOptions().DeleteOldBackups, () =>
                {
                    var current = _runtime.ReadBackupOptions();
                    if (current.Enabled && current.DeleteOldBackups == options.DeleteOldBackups)
                        ApplyBackup(current with { DeleteOldBackups = !current.DeleteOldBackups });
                }));
            if (options.DeleteOldBackups) rows.Add(BackupCountRow(options.MaxCount));
        }
        body.Children.Add(DesktopSettingsPage.Group("Auto Backup", rows.ToArray()));
        _backupError = new TextBlock { Name = "SettingsBackupError", FontSize = 14, LineHeight = 20, Text = _backupUiError, IsVisible = _backupUiError is not null, TextWrapping = TextWrapping.Wrap };
        _backupError.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Error"));
        body.Children.Add(_backupError);
        if (focused is not null) _settingsPage.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == focused)?.Focus();
    }

    private static string BackupPeriodLabel(int hours) => UiText.Get(hours switch
    { 24 => "1 day", 72 => "3 days", 120 => "5 days", 168 => "1 week", 720 => "1 month", _ => UiText.Format("%1$d hours", hours) });

    private Button BackupCountRow(int count)
    {
        var page = _settingsPage;
        Button? row = null;
        bool Current() => !_closingRuntime && !_windowClosed && _settingsPage == page && row is { IsLoaded: true };
        void Save(int value)
        {
            if (!Current() || value == count) return;
            var options = _runtime.ReadBackupOptions();
            if (options.Enabled && options.DeleteOldBackups && options.MaxCount == count)
                ApplyBackup(options with { MaxCount = value });
        }
        async Task Custom()
        {
            if (!Current()) return;
            var dialog = new BackupRetentionDialog(count, ReducedMotion);
            if (await OpenPageDialogAsync(dialog, dialog.Input) == "save" && dialog.ConfirmedCount is { } value)
                Save(value);
        }
        row = DesktopSettingsPage.Row("SettingsBackupCount", UiText.Get("Maximum Backups to Keep"),
            count.ToString(System.Globalization.CultureInfo.InvariantCulture), RoundedIcons.History,
            () => OpenMessageMenu(row!, BackupRetentionDialog.Choices(count, Save, Custom)));
        return row;
    }

    private void ApplyBackup(DesktopBackupOptions options)
    {
        try { _runtime.ConfigureBackup(options); _backupUiError = null; RenderDataSettings(); }
        catch (Exception error) { BackupFailure(error); }
    }

    private void BackupFailure(Exception error)
    {
        _backupUiError = error.Message;
        if (_backupError is null) return;
        _backupError.Text = _backupUiError; _backupError.IsVisible = true;
    }

    private async Task ToggleBackupAsync()
    {
        if (_backupPicking) return;
        var options = _runtime.ReadBackupOptions();
        if (!options.Enabled && options.Directory is null) await ChooseBackupFolderAsync(true);
        else ApplyBackup(options with { Enabled = !options.Enabled });
    }

    private async Task ChooseBackupFolderAsync(bool enable)
    {
        if (!CanPickArchive || _settingsPage is null) return;
        _backupPicking = true;
        try
        {
            _backupUiError = null;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = UiText.Get("Backup Location"), AllowMultiple = false });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            if (_closingRuntime || _windowClosed) return;
            string directory = folder.TryGetLocalPath() ?? throw new NotSupportedException(UiText.Get("Select a local backup directory."));
            ApplyBackup(_runtime.ReadBackupOptions() with { Directory = directory, Enabled = enable || _runtime.ReadBackupOptions().Enabled });
        }
        catch (Exception error) { BackupFailure(error); }
        finally
        {
            _backupPicking = false;
            if (!_closingRuntime && !_windowClosed)
            {
                RenderDataSettings();
                _settingsPage?.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "SettingsBackupEnabled")?.Focus();
            }
        }
    }

    private async Task BackupCategoriesAsync()
    {
        if (_pageDialog is not null) return;
        var original = _runtime.ReadBackupOptions().Categories ?? new(true, true, true, true);
        var dialog = new WebPageDialog(UiText.Get("Choose Backup Content"), ReducedMotion);
        string[] names = [UiText.Get("Conversations"), UiText.Get("Memories and Skills"), UiText.Get("System Prompts"), UiText.Get("Settings")];
        bool[] values = [original.Conversations, original.Memories, original.SystemPrompts, original.Settings];
        var choices = names.Select((name, index) => new MaterialCheckBox { Name = "BackupCategory" + index, Content = name, IsChecked = values[index], HorizontalAlignment = HorizontalAlignment.Stretch }).ToArray();
        var cancel = MaterialControls.DialogAction("Cancel", "CancelBackupContent");
        var accept = MaterialControls.DialogAction("OK", "AcceptBackupContent");
        foreach (var choice in choices)
        {
            dialog.Section.Children.Add(choice);
            choice.IsCheckedChanged += (_, _) => accept.IsEnabled = choices.Any(item => item.IsChecked == true);
        }
        cancel.Click += (_, _) => dialog.Dismiss();
        accept.Click += (_, _) => dialog.Dismiss("apply");
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(accept); dialog.Section.Children.Add(dialog.Footer);
        if (await OpenPageDialogAsync(dialog, dialog) == "apply")
            ApplyBackup(_runtime.ReadBackupOptions() with { Categories = new(choices[0].IsChecked == true, choices[1].IsChecked == true, choices[2].IsChecked == true, choices[3].IsChecked == true) });
    }
}
