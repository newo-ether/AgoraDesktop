using System.Text.Json.Nodes;
using Agora.Storage;

namespace Agora.Execution;

internal readonly record struct ProviderRevision(long Catalog, long Connection)
{
    internal ProviderRevision Next(bool connection) => new(Catalog + 1, connection ? Connection + 1 : Connection);
}

// All catalog and connection generations share the original automation gate.
// Never hold it for a vault prompt, token refresh or model-list request.
internal sealed class ProviderPublication
{
    internal object Gate { get; }
    internal ProviderKeyStore Keys { get; }
    internal DesktopSettingsStore Settings { get; }
    internal ProviderAccounts Accounts { get; }
    private readonly Func<bool> stopping;
    internal bool Stopping => stopping();
    internal ProviderBindings Bindings { get; } = new();
    private readonly Dictionary<string, ProviderRevision> revisions = new(StringComparer.Ordinal);

    internal ProviderPublication(object gate, ProviderKeyStore keys, DesktopSettingsStore settings, Func<bool> stopping)
    {
        Gate = gate;
        Keys = keys;
        Settings = settings;
        this.stopping = stopping;
        Accounts = new(stopping, RefreshProviderBindings);
    }

    internal JsonObject ReadRoot() => JsonNode.Parse(Settings.Read().Json)!.AsObject();
    internal string ReadLanguage() => ToolStrings.Language(ReadRoot()["appLanguage"]?.ToString());
    internal ProviderRevision Revision(string name) => revisions.GetValueOrDefault(name);

    public OpenAiChatConfiguration? ActiveConfiguration
    {
        get { lock (Gate) return !Stopping ? Bindings.Active : null; }
    }

    internal ProviderCatalogSnapshot Catalog(JsonObject root) =>
        new(root, ProviderCatalogJson.Read(root), name => Keys.Active(root, name), BindAccount);

    // Prepare against the proposed catalog, without changing live slots or
    // their credential owners. Only the validated publication advances them.
    internal ProviderBindings.PreparedRefresh PrepareProviderEdit(JsonObject root, string? previous, string? name,
        Func<string, string?> key, bool connection = true, bool cancelAccount = false)
    {
        var catalog = new ProviderCatalogSnapshot(root, ProviderCatalogJson.Read(root), key, BindAccount, connection ? name : null);
        var apply = Bindings.PrepareRefresh(catalog, ProviderCatalogJson.Text(root, "activeProvider"), ProviderCatalogJson.Text(root, "activeModel"),
            Gate, previous, name);
        return commit =>
        {
            if (!apply(commit)) return false;
            if (previous is not null && previous != name)
                revisions[previous] = revisions.GetValueOrDefault(previous).Next(connection);
            if (name is not null) revisions[name] = revisions.GetValueOrDefault(name).Next(connection);
            if (cancelAccount) Accounts.CancelAccountAction(previous!);
            return true;
        };
    }

    // Bulk replacements also have callers without a retained settings page.
    // An optimistic retry may merge another preference, never a new connection.
    internal Action CaptureCatalogOwners(IEnumerable<string> providers)
    {
        var names = providers.Distinct(StringComparer.Ordinal).ToArray();
        (ProviderRevision, AccountLogin?) Identity(string name) =>
            (revisions.GetValueOrDefault(name), (Accounts.GetAccount(name) as IAccountSession)?.Login);
        lock (Gate)
        {
            var owners = names.ToDictionary(name => name, Identity, StringComparer.Ordinal);
            return () =>
            {
                if (Stopping || owners.Any(pair => Identity(pair.Key) != pair.Value))
                    throw new InvalidOperationException("Failed to submit. Please try again.");
            };
        }
    }

    internal ProviderBindings.PreparedRefresh PrepareBindings(JsonObject root, ProviderCatalogSnapshot? catalog = null) =>
        Bindings.PrepareRefresh(catalog ?? Catalog(root), ProviderCatalogJson.Text(root, "activeProvider"), ProviderCatalogJson.Text(root, "activeModel"), Gate);

    // The vault lookup is finished. Only validated bindings can commit the
    // same settings document. A failed write leaves all current slots intact.
    internal bool PublishCatalog(JsonObjectPayload expected, JsonObject root, ProviderBindings.PreparedRefresh refresh,
        params ReadOnlySpan<string> changedProviders)
    {
        if (!refresh(() => Settings.TryPublish(expected, root))) return false;
        foreach (var provider in changedProviders)
            revisions[provider] = revisions.GetValueOrDefault(provider).Next(connection: false);
        Keys.RetireReads();
        return true;
    }

    public void RefreshProviderBindings() =>
        Keys.ReadPublished(Settings,
            root => PrepareBindings(root),
            (_, apply) =>
            {
                if (!apply()) return false;
                Keys.RetireReads();
                return true;
            }, () =>
            {
                Bindings.RevokeCatalog();
                Keys.RetireReads();
            });

    internal AccountBinding? BindAccount(string name)
    {
        lock (Gate)
            return !Stopping && Accounts.GetAccount(name) is IAccountSession { Login: { } login } account
                ? new(this, account, login, revisions.GetValueOrDefault(name).Connection) : null;
    }

    internal (IReadOnlyList<DesktopProviderKeyEntry> Keys, string? ActiveId) ReadProviderKeyState(string name) =>
        Keys.ReadPublished(Settings, root => Keys.Read(root, name));

    internal string? GetProviderKey(string name) =>
        Keys.ReadPublished(Settings, root => Keys.Active(root, name));
}
