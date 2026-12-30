using Agora.Providers;
using Agora.Storage;

namespace Agora.Execution;

/// <summary>
/// One entry of the desktop provider catalog: identity, wire protocol, base URL and the models the
/// user enabled for it. API keys deliberately live in <see cref="IProviderKeyVault"/> (Windows
/// Credential Manager), so this record and settings.json never carry a credential.
/// </summary>
public sealed record DesktopProviderInfo(string Name, ProviderProtocol Protocol, string BaseUrl, bool BuiltIn, IReadOnlyList<string> Models)
{
    // Preserve an imported OpenAI cache opt-out across edits, protocol changes and renames.
    internal bool? PromptCacheEnabled { get; init; }

    /// <summary>Custom providers and the local runner are configured by their base URL; the key-based
    /// built-ins are configured by having a key. Mirrors the phone's providerStatus rules.</summary>
    public bool IsUrlConfigured => !BuiltIn || Protocol == ProviderProtocol.Ollama;

    /// <summary>Built-in sign-in providers authenticate through a browser OAuth session instead of API keys.</summary>
    public bool IsAccountProvider => BuiltIn && DesktopProviderCatalog.IsAccountProvider(Name);
}

/// <summary>A selectable built-in provider the desktop can configure: display name, default base URL and wire protocol.</summary>
public sealed record DesktopProviderOption(string Name, string BaseUrl, ProviderProtocol Protocol);

public enum ProviderState { NotConfigured, NotSignedIn, SignedIn, Address, ApiKey, CredentialsUnavailable }

public readonly record struct ProviderAvailability(ProviderState State, string? Detail = null)
{
    public bool Configured => State is ProviderState.SignedIn or ProviderState.Address or ProviderState.ApiKey;
}
