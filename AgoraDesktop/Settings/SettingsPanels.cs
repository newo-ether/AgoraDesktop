using System;
using System.Collections.Generic;
using Agora.Execution;
using Agora.Execution.FiloManagement;
using Agora.Storage;

namespace AgoraDesktop;

// A panel lives for one navigation unless it owns an editor with pending
// changes. Those editors retain their guards until navigation is admitted.
internal sealed class SettingsPanels(IToolSettingsHost surface, SettingToggle links, string root)
{
    private readonly Dictionary<string, Action<DesktopSettingsPage>> panels = new(StringComparer.Ordinal);
    private McpSettings? mcp;
    private ShellSettings? shell;
    private VoiceSettings? voice;
    private RemoteSettings? remote;
    private InstructionSettings? instructions;
    private VoiceFillerAudio? filler;

    internal VoiceFillerAudio FillerAudio => filler ??= new(root, surface.Writes);
    internal SettingsDocumentation Documentation { get; } = new(links, surface);
    internal bool InstructionBusy => instructions?.Busy == true;
    internal bool GuardNavigation(Action leave) => voice?.GuardNavigation(leave) == true ||
        mcp?.GuardNavigation(leave) == true || shell?.GuardNavigation(leave) == true;

    internal void CloseRemote() => remote?.Close();
    internal void CloseShell() => shell?.Close();
    internal void StopPreview() => voice?.StopPreview();
    internal void ClearInstructions() => instructions = null;

    internal void Open(string destination, DesktopSettingsPage page, bool returningToMcp = false)
    {
        if (destination == "mcp" && returningToMcp && mcp != null) mcp.Open(page, false);
        else if (panels.TryGetValue(destination, out var render)) render(page);
        else throw new ArgumentOutOfRangeException(nameof(destination));
    }

    private void Add(string destination, Action<DesktopSettingsPage> render) => panels.Add(destination, render);

    internal void BindEditors(ShellDeviceCatalog devices, McpServerCatalog servers, IMcpStatus registry,
        Func<IFiloManager> manager)
    {
        Add("shell", page => (shell ??= new(devices, surface)).Open(page));
        Add("mcp", page => (mcp ??= new(servers, registry, surface)).Open(page, true));
        Add("remote", page => (remote ??= new(manager(), surface)).Open(page));
    }

    internal void BindVoice(IVoiceSettingsHost host, IVoiceProfiles profiles, ISpeechService speech,
        VoiceControlPreferences preferences, VoiceDevices? devices) =>
        Add("voice", page => (voice ??= new(profiles, speech, preferences, host, FillerAudio, devices)).Open(page));

    internal void BindPrompts(IPromptSettingsHost host, ISystemPromptCatalog catalog, Func<string?> active,
        InstructionPermissions permissions, InstructionFileStore skills, InstructionFileStore memories,
        InstructionFileStore activeMemory)
    {
        Add("prompts", page => new PromptSettings(catalog, active, host, page).Render());
        Add("skills", page => OpenInstructions(page, true, skills));
        Add("memory", page => OpenInstructions(page, false, memories));

        void OpenInstructions(DesktopSettingsPage page, bool isSkill, InstructionFileStore files)
        {
            instructions = new(page, isSkill, files, activeMemory, permissions, host, host.Writes);
            _ = instructions.OpenAsync();
        }
    }

    internal void BindModels(IImageModels models, ImagePreferences images, IGenerationSettings generation,
        SettingToggle replay, IContextSettings context, ITitleSettings titles, TitlePreferences preferences)
    {
        Add("transcription", page => new ImageSettings(models, images, surface, page).RenderTranscription());
        Add("imagegen", page => new ImageSettings(models, images, surface, page).RenderGeneration());
        Add("generation", page => new GenerationSettings(generation, images, replay, surface, page).Render());
        Add("context", page => new ContextSettings(context, surface, page).Render());
        Add("titlegen", page => new TitleSettings(titles, preferences, surface, page).Render());
    }

    internal void BindAgent(IAgentSettings agent, AgentPreferences preferences, Action refresh, SettingToggle automation,
        SettingToggle ask, SettingValue<int> timeout, Func<int> minutes)
    {
        Add("plan", page => new AgentSettings(agent, preferences, surface, refresh).RenderPlan(page));
        Add("subagent", page => new AgentSettings(agent, preferences, surface, refresh).RenderSubagents(page));
        Add("automation", page => new AutomationSettings(automation, surface).Render(page));
        Add("interaction", page => new InteractionSettings(ask, timeout, surface, page, minutes()).Render());
    }

    internal void BindGeneral(IAppearanceSettings appearance, Action apply, SettingValue<string?> language,
        Action<Avalonia.Vector> rebuild, IDesktopFeedback feedback, SettingToggle updates, ConversationSearchPreferences search)
    {
        Add("appearance", page => new AppearanceSettings(appearance, surface, page, apply).Render());
        Add("language", page => new LanguageSettings(language, surface, page, rebuild).Render());
        Add("about", page => new AboutSettings(feedback, updates, links, surface, page).Render());
        Add("search", page => new ConversationSearchSettings(search, surface, page).Render());
    }

    internal void BindServices(Func<WebSearchConfiguration> search, ProxyConfiguration proxy,
        Func<WebUiService> webUi, UsageLedger usage, Func<DesktopModelNames> names)
    {
        Add("websearch", page => new WebSearchSettings(search(), surface, page).Render());
        Add("proxy", page => new ProxySettings(proxy, surface, page).Render());
        Add("webui", page => new WebUiSettings(webUi(), surface).Render(page));
        Add("usage", page => new UsageSettings(usage, names, surface).Render(page));
    }
}
