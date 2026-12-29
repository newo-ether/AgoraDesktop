using System;
using System.Collections.Generic;
using System.Linq;
using static AgoraDesktop.SettingsIcons;

namespace AgoraDesktop;

// Keep the source strings here. Each shell translates its own copy on open or language change.
internal sealed record DesktopSettingsCategory(string Key, string Title, string Group, string Icon,
    string Description, string? Documentation = null)
{
    internal static IReadOnlyList<DesktopSettingsCategory> All { get; } =
    [
        new("provider", "Providers", "Services", RoundedIcons.Api,
            "API keys, base URL, and provider selection"),
        new("models", "Models", "Services", RoundedIcons.Layers,
            "Enable, disable, and configure AI models", "models"),
        new("prompts", "System Prompts", "Responses", RoundedIcons.Psychology,
            "Create and manage system instructions"),
        new("generation", "Generation", "Responses", GenerationSettingsIcon,
            "LLM parameters", "generation"),
        new("context", "Context", "Responses", RoundedIcons.Memory,
            "Context management", "context"),
        new("titlegen", "Title Generation", "Responses", RoundedIcons.Edit,
            "Auto-generate conversation titles", "title-generation"),
        new("notifications", "Notifications", "Responses", RoundedIcons.Notifications,
            "Local chats and tasks"),
        new("transcription", "Image Transcription", "Multimodal", ImageSearchPath,
            "Use a vision model to describe images for non-vision models", "transcription"),
        new("imagegen", "Image Generation", "Multimodal", AddPhotoAlternateIcon,
            "Generate images from a text prompt", "image-generation"),
        new("voice", "Voice", "Multimodal", SettingsSymbols.Voice,
            "Speech input and read aloud"),
        new("websearch", "Web Search", "Tools", RoundedIcons.Language,
            "Configure web search tool for all providers", "web-search"),
        new("search", "Conversation Search", "Tools", RoundedIcons.Search,
            "Access to conversation history and search method", "search"),
        new("shell", "Shell", "Tools", RoundedIcons.Terminal,
            "Remote shell command execution"),
        new("mcp", "MCP", "Tools", WebChatIcons.Mcp,
            "Connect external tool servers"),
        new("automation", "Automation", "Tools", RoundedIcons.Repeat,
            "Tasks, loops, and scheduling precision", "automation"),
        new("plan", "Plan", "Tools", PlanChecklistPath,
            "Manage the conversation goal and checklist"),
        new("subagent", "Subagents", "Tools", AgentTree,
            "Delegate work to isolated conversations"),
        new("interaction", "Interaction", "Tools", RoundedIcons.QuestionAnswer,
            "Questions the assistant asks you"),
        new("proxy", "Proxy", "Network", ProxyIcons.Lan,
            "Route network traffic through an HTTP or SOCKS proxy", "proxy"),
        new("webui", "WebUI", "Network", SettingsSymbols.Web,
            "Control Agora from a browser"),
        new("remote", "Remote", "Devices", ShellDeviceIcons.Devices,
            "Manage Filo and connect to desktop sessions"),
        new("sync", "Device Sync", "Devices", SettingsSymbols.SyncDesktop,
            "Share selected chats between your devices"),
        new("memory", "Memory", "Memory & Data", RoundedIcons.Description,
            "Active memory and saved files", "memory"),
        new("skills", "Skills", "Memory & Data", RoundedIcons.Extension,
            "Saved instruction files available to the model", "skills"),
        new("data", "Data Control", "Memory & Data", RoundedIcons.Storage,
            "Export or import your data", "import-export"),
        new("usage", "Usage", "Memory & Data", SettingsSymbols.BarChart,
            "Token and request activity"),
        new("appearance", "Appearance", "Appearance & Language", RoundedIcons.Palette,
            "Theme, color scheme, and dynamic color", "appearance"),
        new("language", "Language", "Appearance & Language", RoundedIcons.Translate,
            "Change the app display language"),
        new("about", "About", "About", RoundedIcons.Info,
            "App info, links, and rate the app")
    ];

    private static readonly Dictionary<string, DesktopSettingsCategory> ByKey =
        All.ToDictionary(category => category.Key, StringComparer.Ordinal);

    internal static DesktopSettingsCategory Get(string key) => ByKey[key];

    internal DesktopSettingsCategory Localize() => this with
    {
        Title = UiText.Get(Title), Description = UiText.Get(Description), Group = UiText.Get(Group)
    };
}
