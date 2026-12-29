using System.Text.RegularExpressions;
using Agora.Providers;

namespace Agora.Execution;

public enum ThinkingProviderFamily
{
    Anthropic,
    OpenAi,
    OpenAiCompatible,
    OpenRouter,
    DeepSeek,
    Qwen,
    Groq,
    Gemini,
    Ollama,
    Local
}

public sealed record ModelThinkingCapability(
    bool CanDisableThinking = true,
    string[]? SupportedEfforts = null,
    bool SupportsThinkingBudget = true,
    int MinBudgetTokens = 1,
    int? MaxBudgetTokens = null,
    bool SupportsEffortWithBudget = true,
    bool SupportsSamplingParams = true)
{
    public string[] Efforts => SupportedEfforts ?? DesktopThinkingOptions.Efforts;
    public bool SupportsEffort => Efforts.Length > 0;
    public string? LowestEffort => Efforts.Length > 0 ? Efforts[0] : null;

    public static readonly ModelThinkingCapability Permissive = new();

    public string? NearestEffort(string effort)
    {
        if (Efforts.Length == 0) return null;
        string normalized = DesktopThinkingOptions.NormalizeEffort(effort);
        if (Efforts.Contains(normalized, StringComparer.Ordinal)) return normalized;
        string target = normalized == DesktopThinkingOptions.PersistentEffort ? "medium" : normalized;
        int wanted = Array.IndexOf(DesktopThinkingOptions.Efforts, target);
        if (wanted < 0) return Efforts[0];
        return Efforts.MinBy(candidate =>
        {
            int index = Array.IndexOf(DesktopThinkingOptions.Efforts, candidate);
            int distance = Math.Abs(index - wanted);
            return distance * 2 + (index < wanted ? 1 : 0);
        });
    }

    public int ClampBudget(int tokens) => Math.Clamp(tokens, MinBudgetTokens, MaxBudgetTokens ?? int.MaxValue);
}

public sealed record ResolvedThinking(bool Enabled, string? Effort, int? BudgetTokens, ModelThinkingCapability Capability)
{
    public bool Disabled => !Enabled;
}

public static class ThinkingResolution
{
    public static ResolvedThinking Resolve(
        ModelThinkingCapability capability,
        bool requestedEnabled,
        string requestedEffort,
        bool requestedBudgetEnabled,
        int requestedBudgetTokens)
    {
        if (!requestedEnabled)
        {
            if (capability.CanDisableThinking)
                return new(false, null, null, capability);
            return new(true, capability.LowestEffort, null, capability);
        }

        bool budgetRequested = requestedBudgetEnabled && capability.SupportsThinkingBudget;
        int? budget = budgetRequested ? capability.ClampBudget(requestedBudgetTokens) : null;
        string? effort = budget is not null && !capability.SupportsEffortWithBudget
            ? null
            : capability.NearestEffort(requestedEffort);
        return new(true, effort, budget, capability);
    }
}

public static partial class ModelThinkingCapabilities
{
    private static readonly string[] AllEfforts = DesktopThinkingOptions.Efforts;

    private static readonly ModelThinkingCapability Anthropic = new(
        CanDisableThinking: true,
        SupportedEfforts: ["low", "medium", "high", "xhigh", "max"],
        SupportsThinkingBudget: true,
        MinBudgetTokens: 1024,
        SupportsEffortWithBudget: false,
        SupportsSamplingParams: false);

    private static readonly ModelThinkingCapability AnthropicUndocumented = new(MinBudgetTokens: 1024);

    private static readonly ModelThinkingCapability OpenAi = new(
        CanDisableThinking: true,
        SupportedEfforts: AllEfforts,
        SupportsThinkingBudget: false);

    private static readonly ModelThinkingCapability Gpt6Astra = OpenAi with
    {
        CanDisableThinking = false,
        SupportedEfforts = ["low", "medium", "high", "xhigh", "max"]
    };

    private static readonly ModelThinkingCapability Gpt6SolLuna = OpenAi with
    {
        SupportedEfforts = ["none", "low", "medium", "high", "xhigh", "max"]
    };

    private static readonly ModelThinkingCapability OpenRouter = new(
        CanDisableThinking: true,
        SupportedEfforts: AllEfforts,
        SupportsThinkingBudget: true,
        SupportsEffortWithBudget: false);

    private static readonly ModelThinkingCapability DeepSeek = new(
        CanDisableThinking: true,
        SupportedEfforts: ["low", "high", "max"],
        SupportsThinkingBudget: false);

    private static readonly ModelThinkingCapability QwenHybrid = new(
        CanDisableThinking: true,
        SupportedEfforts: [],
        SupportsThinkingBudget: true,
        MinBudgetTokens: 1,
        MaxBudgetTokens: 32768);

    private static readonly ModelThinkingCapability Qwen38Effort = new(
        CanDisableThinking: true,
        SupportedEfforts: ["low", "medium", "xhigh"],
        SupportsThinkingBudget: true,
        MinBudgetTokens: 1,
        MaxBudgetTokens: 32768,
        SupportsEffortWithBudget: false);

    private static readonly ModelThinkingCapability Groq = new(
        CanDisableThinking: true,
        SupportedEfforts: ["low", "medium", "high"],
        SupportsThinkingBudget: false);

    private static readonly ModelThinkingCapability Gemini = new(
        CanDisableThinking: true,
        SupportedEfforts: ["minimal", "low", "medium", "high"],
        SupportsThinkingBudget: true,
        MinBudgetTokens: 1,
        SupportsEffortWithBudget: false);

    private static readonly ModelThinkingCapability Ollama = new(
        CanDisableThinking: true,
        SupportedEfforts: [],
        SupportsThinkingBudget: false);

    private static readonly ModelThinkingCapability OllamaLevels = Ollama with
    {
        SupportedEfforts = ["low", "medium", "high"]
    };

    private static readonly ModelThinkingCapability Local = new(
        CanDisableThinking: true,
        SupportedEfforts: [],
        SupportsThinkingBudget: false);

    private static readonly HashSet<string> QwenThinkingOnlyModels = new(StringComparer.Ordinal)
    {
        "qwen3.7-max-preview", "qwen3.7-max-2026-05-17", "qwen3-next-80b-a3b-thinking",
        "qwen3-235b-a22b-thinking-2507", "qwen3-30b-a3b-thinking-2507", "qwq-plus"
    };

    private static readonly (string Prefix, int Ceiling)[] AnthropicCeilings =
    [
        ("claude-fable-5", 128_000),
        ("claude-mythos-5", 128_000),
        ("claude-opus-5", 128_000),
        ("claude-sonnet-5", 128_000),
        ("claude-opus-4-8", 128_000),
        ("claude-opus-4-7", 128_000),
        ("claude-opus-4-6", 128_000),
        ("claude-sonnet-4-6", 128_000),
        ("claude-opus-4-5", 64_000),
        ("claude-sonnet-4-5", 64_000),
        ("claude-haiku-4-5", 64_000),
        ("claude-opus-4-1", 32_000),
        ("claude-opus-4", 32_000),
        ("claude-sonnet-4", 64_000),
        ("claude-3-7-sonnet", 64_000),
        ("claude-3-5-sonnet", 8_192),
        ("claude-3-5-haiku", 8_192),
        ("claude-3-opus", 4_096),
        ("claude-3-sonnet", 4_096),
        ("claude-3-haiku", 4_096)
    ];

    private static readonly Regex SnapshotSuffix = new(@"^(?:\d{4,8}|\d{4}-\d{2}-\d{2})$", RegexOptions.Compiled);

    public static ThinkingProviderFamily FamilyFor(string? providerName, string? customProtocolWireValue = null)
    {
        string? protocol = customProtocolWireValue?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(protocol))
        {
            return protocol switch
            {
                "anthropic" or "claude" => ThinkingProviderFamily.Anthropic,
                "google" or "gemini" => ThinkingProviderFamily.Gemini,
                _ => ThinkingProviderFamily.OpenAiCompatible
            };
        }
        return (providerName?.Trim().ToLowerInvariant()) switch
        {
            "anthropic" => ThinkingProviderFamily.Anthropic,
            "openai" or "chatgpt account" => ThinkingProviderFamily.OpenAi,
            "open router" or "openrouter" => ThinkingProviderFamily.OpenRouter,
            "deepseek" or "deepseek account" => ThinkingProviderFamily.DeepSeek,
            "qwen" => ThinkingProviderFamily.Qwen,
            "groq" => ThinkingProviderFamily.Groq,
            "google" or "gemini" => ThinkingProviderFamily.Gemini,
            "ollama" => ThinkingProviderFamily.Ollama,
            "local" => ThinkingProviderFamily.Local,
            _ => ThinkingProviderFamily.OpenAiCompatible
        };
    }

    internal static ThinkingProviderFamily FamilyFor(ProviderProtocol protocol, string? providerName, string? model, string? host)
    {
        switch (protocol)
        {
            case ProviderProtocol.Anthropic: return ThinkingProviderFamily.Anthropic;
            case ProviderProtocol.Gemini: return ThinkingProviderFamily.Gemini;
            case ProviderProtocol.Ollama: return ThinkingProviderFamily.Ollama;
        }
        if (!string.IsNullOrWhiteSpace(providerName))
            return FamilyFor(providerName);
        if (!string.IsNullOrWhiteSpace(model))
        {
            int separator = model.IndexOf(':');
            if (separator > 0)
            {
                var fromPrefix = FamilyFor(model[..separator]);
                if (fromPrefix != ThinkingProviderFamily.OpenAiCompatible) return fromPrefix;
            }
        }
        return (host?.Trim().ToLowerInvariant()) switch
        {
            "api.openai.com" => ThinkingProviderFamily.OpenAi,
            "openrouter.ai" => ThinkingProviderFamily.OpenRouter,
            "api.deepseek.com" => ThinkingProviderFamily.DeepSeek,
            "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" or "dashscope-us.aliyuncs.com" => ThinkingProviderFamily.Qwen,
            "api.groq.com" => ThinkingProviderFamily.Groq,
            _ => ThinkingProviderFamily.OpenAiCompatible
        };
    }

    public static ModelThinkingCapability FamilyDefault(ThinkingProviderFamily family) => family switch
    {
        ThinkingProviderFamily.Anthropic => Anthropic,
        ThinkingProviderFamily.OpenAi => OpenAi,
        ThinkingProviderFamily.OpenAiCompatible => ModelThinkingCapability.Permissive,
        ThinkingProviderFamily.OpenRouter => OpenRouter,
        ThinkingProviderFamily.DeepSeek => DeepSeek,
        ThinkingProviderFamily.Qwen => QwenHybrid,
        ThinkingProviderFamily.Groq => Groq,
        ThinkingProviderFamily.Gemini => Gemini,
        ThinkingProviderFamily.Ollama => Ollama,
        ThinkingProviderFamily.Local => Local,
        _ => ModelThinkingCapability.Permissive
    };

    public static ModelThinkingCapability ForModel(ThinkingProviderFamily family, string modelId, bool responsesApi = false)
    {
        if (responsesApi && family == ThinkingProviderFamily.OpenAi &&
            MatchesSnapshot(NormalizeThinkingModelId(modelId), "gpt-6-3-astra"))
        {
            return Gpt6Astra with
            {
                SupportedEfforts = [.. Gpt6Astra.Efforts, DesktopThinkingOptions.PersistentEffort]
            };
        }

        if (family == ThinkingProviderFamily.OpenAiCompatible && UsesLocalEffortTemplate(modelId))
            return NormalizeThinkingModelId(modelId).StartsWith("qwen", StringComparison.Ordinal)
                ? Local with { SupportedEfforts = ["low", "high", "xhigh"] }
                : Local with { CanDisableThinking = false, SupportedEfforts = ["low", "medium", "high", "xhigh"] };
        string model = modelId.Trim().ToLowerInvariant();
        if (family is ThinkingProviderFamily.OpenAiCompatible or ThinkingProviderFamily.OpenRouter
            or ThinkingProviderFamily.Anthropic or ThinkingProviderFamily.OpenAi or ThinkingProviderFamily.Gemini)
        {
            if (IntrinsicCapability(NormalizeThinkingModelId(model)) is { } intrinsic)
                return intrinsic;
        }

        return family switch
        {
            ThinkingProviderFamily.Anthropic => AnthropicCapability(model),
            ThinkingProviderFamily.OpenAi => model switch
            {
                "gpt-6-astra" => Gpt6Astra,
                "gpt-6-sol" or "gpt-6-luna" => Gpt6SolLuna,
                _ => OpenAi
            },
            ThinkingProviderFamily.Ollama => OllamaCapability(model),
            ThinkingProviderFamily.Qwen => QwenCapability(model),
            ThinkingProviderFamily.Groq => GroqCapability(model),
            _ => FamilyDefault(family)
        };
    }

    private static ModelThinkingCapability? IntrinsicCapability(string model)
    {
        if (MatchesAnySnapshot(model, "glm-5-3", "glm-5-3-flash", "glm-5-3-flashx"))
            return DeepSeek with { CanDisableThinking = false };
        if (MatchesSnapshot(model, "glm-5-2"))
            return DeepSeek with { SupportedEfforts = ["high", "max"] };
        if (MatchesSnapshot(model, "qwen3-8-2-4t-a95b"))
            return Qwen38Effort with { CanDisableThinking = false };
        if (MatchesAnySnapshot(model, "qwen3-8-27b", "qwen3-8-flash-next", "qwen3-8-flash", "qwen3-8-omni-flash")
            || model.StartsWith("qwen3-8-max", StringComparison.Ordinal))
            return Qwen38Effort;
        if (model.StartsWith("deepseek-v4", StringComparison.Ordinal))
            return DeepSeek;
        if (MatchesSnapshot(model, "kimi-k3") || MatchesSnapshot(model, "kimi-k3-1-pro"))
            return DeepSeek with { CanDisableThinking = false };
        if (model.StartsWith("doubao-seed-2-1", StringComparison.Ordinal) || MatchesSnapshot(model, "doubao-seed-evolving"))
            return DeepSeek with { SupportedEfforts = ["low", "medium", "high"] };
        if (MatchesSnapshot(model, "minimax-m3-1-flash"))
            return Gpt6Astra;
        if (MatchesSnapshot(model, "minimax-m3"))
            return Local;
        if (MatchesAnySnapshot(model, "gpt-6-1-sol", "gpt-6-2-sol", "gpt-6-2-astra", "gpt-6-3-astra"))
            return Gpt6Astra;
        if (MatchesSnapshot(model, "gpt-6-1-terra"))
            return Gpt6SolLuna;
        if (MatchesAnySnapshot(model, "claude-opus-5-5", "claude-sonnet-5-5", "claude-fable-5-1"))
            return Anthropic with { CanDisableThinking = false, SupportsThinkingBudget = false };
        if (MatchesAnySnapshot(model, "claude-opus-4-7", "claude-opus-4-8", "claude-haiku-5-5",
            "claude-fable-5-2", "claude-mythos-5-1", "claude-mythos-5-2"))
            return Anthropic with { SupportsThinkingBudget = false };
        if (MatchesAnySnapshot(model, "gemini-4-neon", "gemini-4-hydrogen"))
            return Gemini with { CanDisableThinking = false, SupportedEfforts = ["low", "medium", "high", "xhigh"], SupportsThinkingBudget = false };
        if (MatchesSnapshot(model, "gemini-helium"))
            return Gemini with { CanDisableThinking = false, SupportedEfforts = ["minimal", "low", "medium", "high", "xhigh"], SupportsThinkingBudget = false };
        if (MatchesAnySnapshot(model, "gemini-4-carbon", "gemini-4-argon") || MatchesSnapshot(model, "gemini-3-8-flash"))
            return Gemini with { CanDisableThinking = false, SupportedEfforts = ["low", "medium", "high"], SupportsThinkingBudget = false };
        if (MatchesAnySnapshot(model, "gemini-3-pro", "gemini-3-pro-preview", "gemini-3-1-pro", "gemini-3-1-pro-preview",
            "gemini-3-flash", "gemini-3-flash-preview", "gemini-3-1-flash-lite", "gemini-3-1-flash-lite-preview",
            "gemini-3-7-flash", "gemini-3-6-flash", "gemini-3-5-flash", "gemini-3-5-flash-lite"))
            return Gemini with { CanDisableThinking = false, SupportsThinkingBudget = false };
        if (MatchesSnapshot(model, "grok-4-7") || MatchesSnapshot(model, "grok-4-6"))
            return Gpt6Astra with { SupportedEfforts = ["low", "medium", "high", "xhigh"] };
        if (MatchesSnapshot(model, "grok-4-5"))
            return Gpt6Astra with { SupportedEfforts = ["low", "medium", "high"] };
        if (MatchesSnapshot(model, "step-5-preview") || MatchesSnapshot(model, "step-3-7-flash"))
            return Groq;
        return null;
    }

    private static bool MatchesAnySnapshot(string model, params string[] bases)
    {
        foreach (string baseId in bases)
            if (MatchesSnapshot(model, baseId)) return true;
        return false;
    }

    private static bool MatchesSnapshot(string model, string baseId) =>
        model == baseId ||
        (model.StartsWith(baseId + "-", StringComparison.Ordinal) && SnapshotSuffix.IsMatch(model[(baseId.Length + 1)..]));

    private static ModelThinkingCapability AnthropicCapability(string model)
    {
        if (!model.StartsWith("claude", StringComparison.Ordinal)) return AnthropicUndocumented;
        if (new[] { "claude-3-opus", "claude-3-sonnet", "claude-3-haiku", "claude-3-5-" }.Any(p => model.StartsWith(p, StringComparison.Ordinal)))
            return new(CanDisableThinking: true, SupportedEfforts: [], SupportsThinkingBudget: false, SupportsSamplingParams: true);
        if (model.Contains("4-6", StringComparison.Ordinal) || model.Contains("4.6", StringComparison.Ordinal))
            return Anthropic with { SupportsSamplingParams = true };
        if (new[] { "claude-3-7", "-4-0", "-4-1", "-4-5", "4.0", "4.1", "4.5", "-4-2025" }.Any(m => model.Contains(m, StringComparison.Ordinal)))
            return new(CanDisableThinking: true, SupportedEfforts: [], SupportsThinkingBudget: true,
                MinBudgetTokens: 1024, SupportsEffortWithBudget: false, SupportsSamplingParams: true);
        return AnthropicUndocumented;
    }

    private static ModelThinkingCapability QwenCapability(string model)
    {
        if (MatchesAnySnapshot(model, "qwen4-max", "qwen4-35b-a3b"))
            return Qwen38Effort with { SupportedEfforts = ["low", "high", "xhigh"], MaxBudgetTokens = null };
        if (model is "qwen3.8-max" or "qwen3.8-flash" or "qwen3.8-27b" or "qwen3.8-2.4t-a95b" ||
            model.StartsWith("qwen3.8-max-", StringComparison.Ordinal) || model.StartsWith("qwen3.8-flash-", StringComparison.Ordinal))
            return Qwen38Effort;
        if (model.StartsWith("glm-5.3", StringComparison.Ordinal) || model.StartsWith("zhipu/glm-5.3", StringComparison.Ordinal))
            return new(CanDisableThinking: false, SupportedEfforts: ["low", "high", "max"], SupportsThinkingBudget: false);
        // DashScope ignores thinking_budget on V4.1 Flash and Kimi K3.
        string bare = model[(model.LastIndexOf('/') + 1)..];
        if (bare.StartsWith("kimi-k3", StringComparison.Ordinal) ||
            bare.StartsWith("deepseek-v4.1-flash", StringComparison.Ordinal) ||
            bare.StartsWith("deepseek-v4-1-flash", StringComparison.Ordinal))
            return DeepSeek;
        if (model.StartsWith("deepseek-v4", StringComparison.Ordinal))
            return DeepSeek with { SupportsThinkingBudget = true, MaxBudgetTokens = 32768 };
        if (QwenThinkingOnlyModels.Contains(model) || model.StartsWith("qwq-plus-", StringComparison.Ordinal))
            return QwenHybrid with { CanDisableThinking = false };
        if (model.StartsWith("qwen", StringComparison.Ordinal))
            return QwenHybrid;
        return ModelThinkingCapability.Permissive;
    }

    private static ModelThinkingCapability OllamaCapability(string model)
    {
        int slash = model.LastIndexOf('/');
        string bare = slash >= 0 ? model[(slash + 1)..] : model;
        int colon = bare.IndexOf(':');
        if (colon >= 0) bare = bare[..colon];
        return bare == "gpt-oss" ? OllamaLevels : Ollama;
    }

    private static ModelThinkingCapability GroqCapability(string model)
    {
        if (model.StartsWith("openai/gpt-oss", StringComparison.Ordinal))
            return Groq with { CanDisableThinking = false };
        if (model == "qwen/qwen3.6-27b")
            return Groq with { SupportedEfforts = ["default"] };
        if (model == "qwen/qwen3.8-27b")
            return Groq;
        return ModelThinkingCapability.Permissive with { SupportsThinkingBudget = false };
    }

    public static string NormalizeThinkingModelId(string modelId)
    {
        string value = modelId.Trim().ToLowerInvariant();
        int slash = value.LastIndexOf('/');
        if (slash >= 0) value = value[(slash + 1)..];
        int colon = value.IndexOf(':');
        if (colon >= 0) value = value[..colon];
        return value.Replace('.', '-');
    }

    internal static bool UsesLocalEffortTemplate(string modelId)
    {
        var id = NormalizeThinkingModelId(modelId).Replace(' ', '-').Replace('_', '-').Replace("qwen-4-", "qwen4-");
        return id is "qwen4-35b-a3b" or "muse-glimmer-1-5" ||
            id.StartsWith("qwen4-35b-a3b-", StringComparison.Ordinal) || id.StartsWith("muse-glimmer-1-5-", StringComparison.Ordinal);
    }

    public static bool IsQwen38ModelId(string modelId) =>
        NormalizeThinkingModelId(modelId).StartsWith("qwen3-8-", StringComparison.Ordinal);

    internal static int? AnthropicMaxOutputTokens(string modelId)
    {
        string value = modelId.Trim().ToLowerInvariant();
        int slash = value.LastIndexOf('/');
        if (slash >= 0) value = value[(slash + 1)..];
        value = value.Replace('.', '-');
        foreach (var (prefix, ceiling) in AnthropicCeilings)
            if (value == prefix || value.StartsWith(prefix + "-", StringComparison.Ordinal) || value.StartsWith(prefix + "@", StringComparison.Ordinal))
                return ceiling;
        return null;
    }
}
