using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AgoraDesktop;

// The account editor observes the selected login and never receives a key draft.
internal sealed class ProviderAccountEditor : IProviderEditor
{
    public DesktopSettingsPage Page { get; }
    public string ProviderName => account.ProviderName;
    public bool IsDirty => false;
    private readonly ISettingsSurface surface;
    private readonly ProviderModelSync sync;
    private readonly bool reduced;
    private bool refreshPending;
    private readonly IProviderAccountStatus account;
    private readonly StackPanel accountHost;
    private OAuthAccountState accountState;
    private bool detailsRefreshing;
    private bool detached;
    private TextBlock? accountTitle;
    private TextBlock? accountSupporting;
    private bool? accountSupportingError;
    private ContentControl? accountTrailing;
    private StackPanel? accountInfo;
    private readonly Dictionary<AccountDetailKind, MaterialLoadingValue> accountValues = new();

    internal ProviderAccountEditor(IProviderAccountStatus account, ISettingsSurface surface, ProviderModelSync sync, Action back)
    {
        this.account = account;
        this.surface = surface;
        this.sync = sync;
        reduced = surface.ReducedMotion;
        Page = new DesktopSettingsPage(UiText.ProviderLabel(ProviderName), back, () => reduced);
        accountHost = new StackPanel { Name = "ProviderEditorAccountHost", Spacing = 24 };
        Page.Body.Children.Add(accountHost);
        accountState = account.State;
        RenderAccount();
        if (accountState.SignedIn) StartRefreshDetails();
    }

    public void UpdateAccountState(OAuthAccountState state, bool signedIn)
    {
        if (detached || !ReferenceEquals(state, account.State)) return;
        accountState = state;
        RenderAccount();
        if (signedIn) StartRefreshDetails();
    }

    public void Detach() => detached = true;

    private void StartRefreshDetails()
    {
        if (detached || sync.Stopped) return;
        if (detailsRefreshing)
        {
            refreshPending = true;
            return;
        }
        detailsRefreshing = true;
        RenderAccount();
        _ = RefreshDetailsAsync();
    }

    private async Task RefreshDetailsAsync()
    {
        try
        {
            await sync.RefreshDetailsAsync(account).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sync.Stopped) { }
        catch (Exception failure)
        {
            System.Diagnostics.Trace.TraceWarning("Account details refresh failed ({0}).", failure.GetType().Name);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (detached || sync.Stopped || !ReferenceEquals(sync.Accounts.GetAccount(ProviderName), account)) return;
                detailsRefreshing = false;
                accountState = account.State;
                bool refresh = refreshPending && accountState.SignedIn;
                refreshPending = false;
                if (refresh) StartRefreshDetails();
                else RenderAccount();
            });
        }
    }

    // Account rows stay mounted while the state changes so each figure can cross-fade with
    // the loading capsule; only their contents are swapped in place.
    private void RenderAccount()
    {
        if (accountTitle is null) BuildAccount();
        var state = accountState;
        accountTitle!.Text = state.Busy
            ? UiText.Get("Waiting for the browser…")
            : state.SignedIn
                ? state.Account ?? UiText.Get("Signed in")
                : UiText.Get("Not signed in");
        accountSupporting!.Text = state switch
        {
            { Error: { } errorText } => AccountPresentation.Error(UiText.Language, errorText),
            { DeviceCode: { } code } => string.Format(CultureInfo.CurrentCulture, UiText.Get("Enter code {0}"), code),
            { SignedIn: true } => UiText.Get("Signed in"),
            _ when account.ProviderName == OpenCodeAccount.ProviderDisplayName => UiText.Get("Sign in with an OpenCode Go subscription."),
            _ => UiText.Get("Sign in with your account in the browser. No API key needed.")
        };
        bool error = state.Error is not null;
        if (accountSupportingError != error)
        {
            accountSupportingError = error;
            accountSupporting.Bind(TextBlock.ForegroundProperty, accountSupporting.GetResourceObservable(error ? "Error" : "Muted"));
        }

        Control trailing;
        if (state.Busy)
        {
            var spinner = new MaterialCircularProgress(18, 2, reduced) { VerticalAlignment = VerticalAlignment.Center };
            spinner.Bind(MaterialCircularProgress.ForegroundProperty, spinner.GetResourceObservable("Primary"));
            trailing = BuildAccountActionButton("ProviderAccountCancel", UiText.Get("Cancel"), spinner, () => sync.Accounts.CancelAccountAction(ProviderName));
        }
        else if (state.SignedIn)
        {
            var icon = new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.Logout), VerticalAlignment = VerticalAlignment.Center };
            trailing = BuildAccountActionButton("ProviderAccountSignOut", UiText.Get("Sign Out"), icon, () => sync.Accounts.StartAccountSignOut(ProviderName));
        }
        else
        {
            var icon = new MaterialIcon { Width = 18, Height = 18, Data = StreamGeometry.Parse(RoundedIcons.Login), VerticalAlignment = VerticalAlignment.Center };
            trailing = BuildAccountActionButton("ProviderAccountSignIn", UiText.Get("Sign In"), icon, () => sync.Accounts.StartAccountSignIn(ProviderName));
        }
        accountTrailing!.Content = trailing;

        bool showInfo = state.SignedIn && account.DetailKinds.Count > 0;
        if (accountInfo is not null) accountInfo.IsVisible = showInfo;
        if (!showInfo) return;
        foreach (var kind in account.DetailKinds)
        {
            string? value = state.Details.FirstOrDefault(d => d.Kind == kind)?.Value;
            // ProviderAccountSettings: StatsLoadingValue(loading = detailsRefreshing && value == null).
            bool loading = value is null && detailsRefreshing;
            string displayValue = value ?? (kind != AccountDetailKind.Plan
                ? "—"
                : state.PlanAccessGranted
                    ? UiText.Get("Access granted · Tier not shared")
                    : UiText.Get("Unknown"));
            accountValues[kind].Update(displayValue, loading);
        }
    }

    private void BuildAccount()
    {
        var leading = new MaterialIcon
        {
            Width = 24,
            Height = 24,
            Data = StreamGeometry.Parse(RoundedIcons.AccountCircle),
            VerticalAlignment = VerticalAlignment.Center
        };
        leading.Bind(MaterialIcon.ForegroundProperty, leading.GetResourceObservable("Primary"));

        accountTitle = new TextBlock
        {
            Name = "ProviderAccountTitle",
            FontSize = 16,
            LineHeight = 20,
            LetterSpacing = .5,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap
        };
        accountTitle.Bind(TextBlock.ForegroundProperty, accountTitle.GetResourceObservable("OnSurface"));

        accountSupporting = new TextBlock
        {
            Name = "ProviderAccountSupporting",
            FontSize = 13,
            LineHeight = 17,
            LetterSpacing = .25,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap
        };

        var labels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(accountTitle);
        labels.Children.Add(accountSupporting);

        accountTrailing = new ContentControl { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*,Auto") };
        grid.Children.Add(leading);
        Grid.SetColumn(labels, 2);
        grid.Children.Add(labels);
        Grid.SetColumn(accountTrailing, 3);
        grid.Children.Add(accountTrailing);

        var accountRow = new Border
        {
            Name = "ProviderAccountRow",
            Padding = new Thickness(16),
            Child = grid
        };
        accountRow.Bind(Border.BackgroundProperty, accountRow.GetResourceObservable("Tonal1"));
        accountHost.Children.Add(DesktopSettingsPage.Group("Account", accountRow));

        if (account.DetailKinds.Count == 0) return;
        var detailRows = new List<Control>(account.DetailKinds.Count);
        foreach (var kind in account.DetailKinds)
        {
            string detailLabel = kind switch
            {
                AccountDetailKind.Plan => UiText.Get("Plan"),
                AccountDetailKind.Balance => UiText.Get("Topped-up balance"),
                AccountDetailKind.BonusBalance => UiText.Get("Granted balance"),
                _ => ""
            };
            string detailIcon = kind switch
            {
                AccountDetailKind.Plan => RoundedIcons.WorkspacePremium,
                AccountDetailKind.Balance => RoundedIcons.AccountBalanceWallet,
                AccountDetailKind.BonusBalance => RoundedIcons.CardGiftcard,
                _ => RoundedIcons.AccountCircle
            };

            var icon = new MaterialIcon
            {
                Width = 24,
                Height = 24,
                Data = StreamGeometry.Parse(detailIcon),
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable("Primary"));

            var detailLabels = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var valueText = new TextBlock
            {
                Name = "ProviderAccountDetailValue" + kind,
                FontSize = 16,
                LineHeight = 20,
                LetterSpacing = .5,
                FontWeight = FontWeight.Medium,
                TextWrapping = TextWrapping.Wrap
            };
            valueText.Bind(TextBlock.ForegroundProperty, valueText.GetResourceObservable("OnSurface"));
            var value = new MaterialLoadingValue(valueText, 88, 20, loading: false, reduced, "ProviderAccountDetailPlaceholder" + kind);
            accountValues[kind] = value;
            var labelText = new TextBlock
            {
                Text = detailLabel,
                FontSize = 13,
                LineHeight = 17,
                LetterSpacing = .25,
                FontWeight = FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap
            };
            labelText.Bind(TextBlock.ForegroundProperty, labelText.GetResourceObservable("Muted"));
            detailLabels.Children.Add(value);
            detailLabels.Children.Add(labelText);

            var detailGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,16,*") };
            detailGrid.Children.Add(icon);
            Grid.SetColumn(detailLabels, 2);
            detailGrid.Children.Add(detailLabels);

            var row = new Border
            {
                Name = "ProviderAccountDetail" + kind,
                Padding = new Thickness(16),
                Child = detailGrid
            };
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("Tonal1"));
            detailRows.Add(row);
        }
        accountInfo = DesktopSettingsPage.Group("Account Info", [.. detailRows]);
        accountInfo.IsVisible = false;
        accountHost.Children.Add(accountInfo);
    }

    private Button BuildAccountActionButton(string name, string label, Control leading, Action click)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(leading);
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 14,
            LineHeight = 20,
            LetterSpacing = .1,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });
        var button = new MaterialButton
        {
            Name = name,
            Classes = { "textAction" },
            CornerRadius = new CornerRadius(20),
            VerticalAlignment = VerticalAlignment.Center,
            Content = content
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            if (detached || sync.Stopped || !surface.IsCurrent(Page) || !button.IsLoaded || accountTrailing?.Content != button ||
                !ReferenceEquals(sync.Accounts.GetAccount(ProviderName), account) || !ReferenceEquals(accountState, account.State)) return;
            click();
        };
        return button;
    }
}
