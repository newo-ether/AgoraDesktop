using System.Text.Json;
using Agora.Providers;

namespace Agora.Execution;

public sealed record ModelControls(bool Thinking, bool CanDisable, bool Budget, bool RequiredBudget,
    string[] Efforts, bool ServiceTier)
{
    internal static readonly ModelControls Unavailable = new(false, false, false, false, [], false);
}

public sealed partial class OpenAiChatConfiguration
{
    public ThinkingProviderFamily ThinkingFamily() =>
        ModelThinkingCapabilities.FamilyFor(Protocol, CatalogProvider, Model, Endpoint.Host);

    public ModelThinkingCapability ThinkingCapability() =>
        ModelThinkingCapabilities.ForModel(ThinkingFamily(), ApiModel, ResponsesApi);

    public bool UsesPersistentReasoning(DesktopThinkingOptions settings)
    {
        if (!ResponsesApi) return false;
        var resolved = ResolveThinking(settings);
        return resolved.Enabled && resolved.Effort == DesktopThinkingOptions.PersistentEffort;
    }

    internal ResolvedThinking ResolveThinking(DesktopThinkingOptions settings)
    {
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        return ThinkingResolution.Resolve(ThinkingCapability(), requestedEnabled, settings.Effort,
            settings.BudgetEnabled, settings.BudgetTokens);
    }

    // Read the same protocol and model policy as ApplyGenerationControls. A caller's
    // explicit endpoint options take precedence over conversational overrides.
    public ModelControls ControlsFor(DesktopThinkingOptions settings)
    {
        var options = Options.Element;
        bool Has(string key) => options.TryGetProperty(key, out _);
        var off = ModelControls.Unavailable;
        var capability = ThinkingCapability();
        bool serviceTier = Protocol == ProviderProtocol.OpenAiResponses && !Has("service_tier");

        switch (Protocol)
        {
            case ProviderProtocol.OpenAiResponses:
                if (Has("reasoning")) return off with { ServiceTier = serviceTier };
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
                    capability.Efforts, serviceTier);
            case ProviderProtocol.Anthropic:
                bool hasControls = capability.SupportsEffort || capability.SupportsThinkingBudget;
                if (!hasControls || Has("thinking")) return off;
                bool requiredBudget = capability.SupportsThinkingBudget && !capability.SupportsEffort;
                string[] efforts = Has("output_config") ? [] : capability.Efforts;
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, requiredBudget,
                    efforts, false);
            case ProviderProtocol.Gemini:
                if (options.TryGetProperty("generationConfig", out var generation) &&
                    generation.ValueKind == JsonValueKind.Object && generation.TryGetProperty("thinkingConfig", out _))
                    return off;
                return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
                    capability.Efforts, false);
            case ProviderProtocol.Ollama:
                if (Has("think")) return off;
                return new(true, capability.CanDisableThinking, false, false, capability.Efforts, false);
        }

        if (Has("reasoning_effort") || Has("thinking") || Has("enable_thinking") || Has("thinking_budget") || Has("reasoning"))
            return off;
        return new(true, capability.CanDisableThinking, capability.SupportsThinkingBudget, false,
            capability.Efforts, false);
    }

    public DesktopThinkingOptions DisplayThinking(DesktopThinkingOptions settings)
    {
        var controls = ControlsFor(settings);
        var capability = ThinkingCapability();
        bool requestedEnabled = settings.Enabled && settings.Effort != "none";
        bool effectiveEnabled = controls.Thinking && (!controls.CanDisable || requestedEnabled);
        string displayedEffort = controls.Efforts.Length == 0
            ? settings.Effort
            : !requestedEnabled && !controls.CanDisable
                ? capability.LowestEffort ?? settings.Effort
                : capability.NearestEffort(settings.Effort) ?? settings.Effort;
        return settings with
        {
            Enabled = effectiveEnabled,
            Effort = displayedEffort,
            BudgetEnabled = controls.Budget && (controls.RequiredBudget || settings.BudgetEnabled),
            ServiceTierEnabled = controls.ServiceTier && settings.ServiceTierEnabled
        };
    }
}
