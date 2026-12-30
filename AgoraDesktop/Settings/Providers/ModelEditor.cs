using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using static AgoraDesktop.ProviderUi;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

internal sealed class ModelEditor(IProviderSettingsHost host, ModelEdits edits, Action refresh)
{
    private string? _lastModelProvider;

    public async Task OpenCustomModelDialogAsync(DesktopSettingsPage page, IModelSelection catalog,
        DesktopModelReference? original = null)
    {
        if (host.DialogOpen || !host.IsCurrent(page)) return;
        var providers = catalog.Providers;
        if (providers.Count == 0) { host.Notice(UiText.Get("Add a provider before adding a custom model.")); return; }
        bool creating = original is null;
        var chosen = providers.FirstOrDefault(p => p.Name == (original?.Provider ?? _lastModelProvider)) ?? providers[0];
        _lastModelProvider = chosen.Name;
        var names = catalog.Names;
        string rawAlias = original is null ? "" : names.RawAlias(original);
        string initialAlias = original is null ? "" : names.Alias(original);
        bool? showName = original is null ? null : catalog.ModelProviderNameOverride(original);
        var dialog = new MaterialPageDialog(UiText.Get(creating ? "Add Custom Model" : "Edit Custom Model"), host.ReducedMotion);
        var model = ModelInput(creating ? "CustomModelId" : "CustomModelEditId", original?.Model ?? "");
        var alias = ModelInput(creating ? "CustomModelAlias" : "CustomModelEditAlias", initialAlias);
        var context = new ModelContextField(catalog, original);
        var tag = SettingsControls.Glyph(RoundedIcons.Tag);
        tag.Margin = new Thickness(12, 0, 0, 0);
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        tag.IsHitTestVisible = false;
        model.MinHeight = 0;
        model.Padding = new Thickness(50, 0, 14, 0);
        var idField = new MaterialOutlinedField(UiText.Get("Model ID"),
            new Grid { Height = 56, Children = { model, tag } }, floating: true, labelInset: 46);
        var duplicate = ProviderDialogError();
        duplicate.Margin = new Thickness(16, 4, 16, 0);
        duplicate.Text = UiText.Get("This model already exists");
        var error = ProviderDialogError();
        var visibility = ProviderNameSwitch(ShowName, () => showName = !ShowName());
        var save = MaterialControls.DialogAction(creating ? "Add" : "Save", creating ? "ConfirmCustomModel" : "ConfirmCustomModelEdit");
        bool ShowName() => showName ?? (ModelId().Length > 0 && !chosen.BuiltIn);
        string ModelId() => model.Text?.Trim() ?? "";
        void Validate()
        {
            var pending = new DesktopModelReference(chosen.Name, ModelId());
            bool exists = pending != original && chosen.Models.Contains(pending.Model, StringComparer.Ordinal);
            idField.SetError(exists);
            duplicate.IsVisible = exists;
            context.Validate(pending);
            save.IsEnabled = pending.Model.Length > 0 && !exists && context.Valid;
            visibility.IsChecked = ShowName();
            error.IsVisible = false;
        }

        var fields = new StackPanel { Spacing = 12 };
        fields.Children.Add(ProviderPicker(dialog, providers, chosen, provider =>
        {
            chosen = provider;
            _lastModelProvider = provider.Name;
            Validate();
        }));
        fields.Children.Add(new StackPanel { Children = { idField, duplicate } });
        fields.Children.Add(new MaterialOutlinedField(UiText.Get("Alias"), alias, floating: true));
        dialog.Section.Children.Add(fields);
        dialog.Section.Children.Add(visibility);
        dialog.Section.Children.Add(context.View);
        dialog.Section.Children.Add(error);

        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 24, 0, 0) };
        if (!creating)
        {
            var delete = MaterialControls.DialogAction("Delete", "DeleteCustomModel");
            delete.Bind(Button.ForegroundProperty, delete.GetResourceObservable("Error"));
            delete.Click += (_, _) => dialog.Dismiss("delete");
            actions.Children.Add(delete);
        }
        var cancel = MaterialControls.DialogAction("Cancel", creating ? "CancelCustomModel" : "CancelCustomModelEdit");
        cancel.Click += (_, _) => dialog.Dismiss();
        model.TextChanging += (_, _) => Validate();
        context.Input.TextChanging += (_, _) => Validate();
        save.Click += async (_, _) =>
        {
            if (!save.IsLoaded || !dialog.Section.IsHitTestVisible || !host.IsCurrent(page)) return;
            Validate();
            if (!save.IsEnabled) return;
            var target = new DesktopModelReference(chosen.Name, ModelId());
            var nextAlias = EditedAlias(alias, initialAlias, rawAlias);
            var visible = ShowName();
            var change = context.Edit;
            await edits.SaveAsync(page, dialog, () => catalog.SaveCustomModel(original, target, nextAlias, visible, change),
                "saved", failure => ShowProviderDialogError(error, failure), original?.Prefixed, target.Prefixed);
        };
        Validate();
        dialog.Footer.Margin = default;
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(save);
        Grid.SetColumn(dialog.Footer, 1);
        actions.Children.Add(dialog.Footer);
        dialog.Section.Children.Add(actions);
        var outcome = await host.ShowAsync(dialog, dialog);
        if (!host.IsCurrent(page)) return;
        if (outcome == "delete" && original is not null) await RemoveModelAsync(page, catalog, original, initialAlias);
        else if (outcome == "saved" || error.IsVisible) refresh();
    }

    private MaterialOutlinedField ProviderPicker(MaterialPageDialog dialog, IReadOnlyList<DesktopProviderInfo> providers,
        DesktopProviderInfo selected, Action<DesktopProviderInfo> change)
    {
        var icon = new MaterialIcon { VerticalAlignment = VerticalAlignment.Center };
        var arrow = SettingsControls.Glyph("M7 10l5 5 5-5z", 24);
        var value = new TextBlock { FontSize = 16, FontWeight = FontWeight.Normal, LineHeight = 24,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,24"), ColumnSpacing = 14 };
        Grid.SetColumn(value, 1);
        Grid.SetColumn(arrow, 2);
        content.Children.Add(icon);
        content.Children.Add(value);
        content.Children.Add(arrow);
        var button = new MaterialButton
        {
            Name = "CustomModelProvider", Content = content, Height = 56,
            Padding = new Thickness(12, 0), CornerRadius = new CornerRadius(16),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var field = new MaterialOutlinedField(UiText.Get("Provider"), button);
        static string Glyph(DesktopProviderInfo provider) => provider.BuiltIn ? ProviderIcons.For(provider.Name) : RoundedIcons.Api;
        void Present(DesktopProviderInfo provider)
        {
            value.Text = provider.Name;
            icon.Data = StreamGeometry.Parse(Glyph(provider));
            icon.Width = icon.Height = provider.BuiltIn ? 20 : 24;
            AutomationProperties.SetName(button, UiText.Get("Provider") + " " + provider.Name);
        }
        Present(selected);
        button.Click += (_, _) =>
        {
            if (host.MenuOpen) return;
            dialog.CanDismiss = false;
            field.SetExpanded(true);
            arrow.RenderTransform = new RotateTransform(180);
            var entries = providers.Select(provider => new MaterialMenuItem("CustomModelProvider" + SafeName(provider.Name),
                provider.Name, Glyph(provider), () => { Present(provider); change(provider); }, IconSize: provider.BuiltIn ? 20 : 24));
            host.ShowMenu(button, entries, onClosed: () =>
            {
                dialog.CanDismiss = true;
                field.SetExpanded(false);
                arrow.RenderTransform = null;
            });
        };
        return field;
    }

    private static TextBox ModelInput(string name, string value) => new MaterialTextField
    {
        Name = name, Text = value, FontSize = 16,
        MinHeight = 56, Padding = new Thickness(15, 0), VerticalContentAlignment = VerticalAlignment.Center
    };

    private sealed class ModelContextField
    {
        private readonly int global;
        private readonly MaterialOutlinedField field;
        private readonly TextBlock hint = new()
        {
            Name = "ModelContextHint", FontSize = 13, LineHeight = 18, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 4, 16, 0)
        };
        private bool changed;
        public TextBox Input { get; }
        public StackPanel View { get; }
        public bool Valid => string.IsNullOrWhiteSpace(Input.Text) || Tokens != null;
        private int? Tokens => ModelContextDefaults.Parse(Input.Text ?? "");
        public ModelContextEdit? Edit => changed ? new(Tokens) : null;

        public ModelContextField(ICustomModelEditor runtime, DesktopModelReference? original)
        {
            global = runtime.DefaultContextWindow;
            var saved = original == null ? null : runtime.ModelContextOverride(original);
            Input = ModelInput("ModelContextWindow", saved?.ToString() ?? "");
            Input.TextChanging += (_, _) => changed = true;
            var title = UiText.Get("Default Context Window");
            AutomationProperties.SetName(Input, title);
            field = new MaterialOutlinedField(title, Input, floating: true);
            hint.Bind(TextBlock.ForegroundProperty, hint.GetResourceObservable("Muted"));
            View = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Children = { field, hint } };
            if (original != null) Validate(original);
        }

        public void Validate(DesktopModelReference model)
        {
            int? automatic = ModelContextDefaults.Automatic(model);
            var size = (automatic ?? global).ToString("N0");
            field.SetError(!Valid);
            hint.Text = !Valid ? UiText.Get("Enter 128 to 100,000,000 tokens") :
                !string.IsNullOrWhiteSpace(Input.Text) ? UiText.Format("Clear to use %1$s tokens", size) :
                automatic == null ? UiText.Format("Global default · %1$s tokens", size) :
                UiText.Format("Matched model · %1$s tokens", size);
        }
    }

    private static string EditedAlias(TextBox input, string initial, string raw)
    {
        string edited = input.Text?.Trim() ?? "";
        return edited == initial.Trim() ? raw : edited;
    }

    private static ToggleButton ProviderNameSwitch(Func<bool> read, Action toggle)
    {
        string title = UiText.Get("Show Provider name");
        var summary = new TextBlock { Text = UiText.Get("Append the Provider name to the model name."),
            FontSize = 12, LineHeight = 16, TextWrapping = TextWrapping.Wrap };
        summary.Bind(TextBlock.ForegroundProperty, summary.GetResourceObservable("Muted"));
        var labels = new StackPanel { Margin = new Thickness(8, 0, 12, 0),
            Children = { new TextBlock { Text = title, FontSize = 16, LineHeight = 24, FontWeight = FontWeight.Normal,
                TextWrapping = TextWrapping.Wrap }, summary } };
        var mark = new MaterialSwitch { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(mark, 1);
        var row = new ToggleButton
        {
            Name = "ModelShowProviderName", Classes = { "desktopSettingsSwitch" },
            Content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { labels, mark } },
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(16), Padding = new Thickness(8, 12), Margin = new Thickness(-8, 8, -8, 0),
            Background = Brushes.Transparent
        };
        AutomationProperties.SetName(row, title);
        MaterialControls.BindSwitch(row, read, () => { toggle(); return Task.CompletedTask; });
        return row;
    }

    public async Task OpenRenameModelDialogAsync(DesktopSettingsPage page, IModelSelection catalog,
        DesktopProviderInfo provider, string model)
    {
        if (host.DialogOpen || !host.IsCurrent(page)) return;
        var reference = new DesktopModelReference(provider.Name, model);
        var names = catalog.Names;
        string raw = names.RawAlias(reference);
        string initial = names.Alias(reference);
        string apiName = names.ApiName(model);
        bool show = catalog.ModelProviderNameOverride(reference) ?? !provider.BuiltIn;
        var dialog = new MaterialPageDialog(UiText.Get("Rename Model"), host.ReducedMotion);
        var current = new TextBlock
        {
            Name = "RenameModelCurrentId", Text = UiText.Get("Current ID: %1$s").Replace("%1$s", apiName),
            FontSize = 11, LineHeight = 16, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        current.Bind(TextBlock.ForegroundProperty, current.GetResourceObservable("Muted"));
        var context = new ModelContextField(catalog, reference);
        var alias = ModelInput("RenameModelAlias", initial);
        alias.GotFocus += (_, _) => alias.PlaceholderText = apiName;
        alias.LostFocus += (_, _) => alias.PlaceholderText = null;
        var visibility = ProviderNameSwitch(() => show, () => show = !show);
        visibility.IsChecked = show;
        var error = ProviderDialogError();
        dialog.Section.Children.Add(current);
        dialog.Section.Children.Add(new MaterialOutlinedField(UiText.Get("Alias"), alias, floating: true));
        dialog.Section.Children.Add(visibility);
        dialog.Section.Children.Add(context.View);
        dialog.Section.Children.Add(error);
        var cancel = MaterialControls.DialogAction("Cancel", "CancelRenameModel");
        cancel.Click += (_, _) => dialog.Dismiss();
        var save = MaterialControls.DialogAction("Save", "ConfirmRenameModel");
        context.Input.TextChanging += (_, _) =>
        {
            context.Validate(reference);
            save.IsEnabled = context.Valid;
        };
        save.Click += async (_, _) =>
        {
            if (!save.IsLoaded || !dialog.Section.IsHitTestVisible || !host.IsCurrent(page)) return;
            var nextAlias = EditedAlias(alias, initial, raw);
            var visible = show;
            var change = context.Edit;
            await edits.SaveAsync(page, dialog, () => catalog.SetModelAlias(reference, nextAlias, visible, change),
                "saved", failure => ShowProviderDialogError(error, failure));
        };
        dialog.Footer.Children.Add(cancel);
        dialog.Footer.Children.Add(save);
        dialog.Section.Children.Add(dialog.Footer);
        var outcome = await host.ShowAsync(dialog, dialog);
        if (host.IsCurrent(page) && (outcome == "saved" || error.IsVisible)) refresh();
    }

    private async Task RemoveModelAsync(DesktopSettingsPage page, IModelSelection catalog, DesktopModelReference original, string label)
    {
        if (host.DialogOpen || !host.IsCurrent(page)) return;
        var dialog = new MaterialPageDialog(UiText.Get("Delete Custom Model?"), host.ReducedMotion);
        var text = new TextBlock { Text = UiText.Get("Remove %1$s from custom models?").Replace("%1$s", label),
            FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable("OnSurface"));
        var cancel = MaterialControls.DialogAction("Cancel", "CancelModelRemove");
        var confirm = MaterialControls.DialogAction("Delete", "ConfirmModelRemove");
        confirm.Bind(Button.ForegroundProperty, confirm.GetResourceObservable("Error"));
        cancel.Click += (_, _) => dialog.Dismiss();
        confirm.Click += async (_, _) =>
        {
            if (!confirm.IsLoaded || !dialog.Section.IsHitTestVisible || !host.IsCurrent(page)) return;
            await edits.SaveAsync(page, dialog, () => catalog.SaveCustomModel(original, null),
                "removed", failure => text.Text = UiText.Get(failure.Message), original.Prefixed);
        };
        dialog.Section.Children.Add(text);
        dialog.Footer.Children.Add(cancel); dialog.Footer.Children.Add(confirm); dialog.Section.Children.Add(dialog.Footer);
        await host.ShowAsync(dialog, cancel);
        if (host.IsCurrent(page)) refresh();
    }

    private TextBlock ProviderDialogError()
    {
        var error = new TextBlock { Name = "ProviderDialogError", FontSize = 13, LineHeight = 18, TextWrapping = TextWrapping.Wrap,
            IsVisible = false, Margin = new Thickness(0, 12, 0, 0) };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("Error"));
        return error;
    }

    private void ShowProviderDialogError(TextBlock error, Exception failure)
    {
        error.Text = failure is InvalidOperationException or ArgumentException ? UiText.Get(failure.Message) : UiText.Detail(UiText.Get("Could not save"), failure.GetType().Name);
        error.IsVisible = true;
    }
}
