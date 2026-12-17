using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace AgoraDesktop;

public partial class MainWindow
{
    private bool _showAllImageModels;

    private Button ImageModelRow(string name, string? selected, string placeholder, Action click,
        Control? trailing = null, string? placeholderDescription = null, DesktopModelNames? names = null)
    {
        names ??= _runtime.ReadModelNames();
        var parsed = DesktopModelReference.TryParse(selected ?? "", out var model);
        var provider = parsed ? names.ProviderName(model.Provider) : "";
        var row = DesktopSettingsPage.Row(name, parsed ? names.Alias(model) : UiText.Get(placeholder),
            parsed ? provider : UiText.Get(placeholderDescription ?? ""), parsed ? ProviderIcons.For(provider) : RoundedIcons.Layers,
            click, trailing);
        row.MinHeight = 64;
        row.VerticalContentAlignment = VerticalAlignment.Center;
        var grid = (Grid)row.Content!;
        var labels = (StackPanel)grid.Children[1];
        if (!parsed)
        {
            grid.Children[0].Bind(WebIcon.ForegroundProperty, this.GetResourceObservable("EmptyIconInk"));
            labels.Children[0].Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
        }
        var description = (TextBlock)labels.Children[1];
        if (parsed) { description.FontSize = 12; description.LineHeight = 16; }
        description.Opacity = .6;
        return row;
    }

    private Task SelectImageModelAsync(string title, IEnumerable<DesktopModelReference> models, string? selected,
        Action<string> save, bool imagesOnly = false, string? emptyChoice = null) =>
        OpenImageModelDialogAsync(title, models, selected, save, null, imagesOnly, emptyChoice);

    private Task AddImageModelsAsync(string title, IEnumerable<DesktopModelReference> models, Action<string[]> save) =>
        OpenImageModelDialogAsync(title, models, null, null, save, false, null);

    private async Task OpenImageModelDialogAsync(string title, IEnumerable<DesktopModelReference> models, string? selected,
        Action<string>? choose, Action<string[]>? add, bool imagesOnly, string? emptyChoice)
    {
        if (_pageDialog is not null) return;
        var dialog = new WebPageDialog(UiText.Get(title), ReducedMotion, scaleFromCenter: true);
        var names = _runtime.ReadModelNames();
        var all = models.DistinctBy(model => model.Prefixed).ToArray();
        if (imagesOnly || add is not null) all = all.OrderBy(m => m.Prefixed, StringComparer.Ordinal).ToArray();
        var pending = new HashSet<string>(StringComparer.Ordinal);
        string? picked = null;
        Control Choice(DesktopModelReference? model)
        {
            string id = model?.Prefixed ?? "";
            bool active = (selected ?? "") == id && add is null;
            var label = model is null ? UiText.Get(emptyChoice ?? "") : names.Alias(model);
            var labels = new StackPanel { Margin = new Thickness(28, 0, 0, 0) };
            labels.Children.Add(new TextBlock { Text = label, FontSize = 16, LineHeight = 24,
                FontWeight = active ? FontWeight.Bold : add is null ? FontWeight.Normal : FontWeight.Medium,
                TextWrapping = TextWrapping.Wrap });
            if (model is not null)
            {
                var provider = new TextBlock { Text = names.ProviderName(model.Provider), FontSize = 12, LineHeight = 16,
                    TextWrapping = TextWrapping.Wrap };
                provider.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                labels.Children.Add(provider);
            }
            ToggleButton choice;
            if (add is null)
            {
                choice = new RadioButton { GroupName = "ImageModelOptions", IsChecked = active };
                choice.Click += (_, _) => { picked = id; dialog.Dismiss("selected"); };
            }
            else
            {
                choice = new CheckBox { IsChecked = pending.Contains(id) };
                choice.Click += (_, _) =>
                {
                    if (choice.IsChecked == true) pending.Add(id);
                    else pending.Remove(id);
                };
            }
            choice.Name = "ImageModelChoice";
            choice.Tag = id;
            choice.Classes.Add("interactionChoice");
            choice.Content = labels;
            choice.Padding = new Thickness(28, model is null ? 12 : 16, 16, model is null ? 12 : 16);
            choice.MinHeight = model is null ? 72 : 80;
            choice.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(choice, label);
            return choice;
        }

        var options = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            // A virtualized container briefly has no content while recycling. Only the explicit preference row can be empty.
            ItemTemplate = new FuncDataTemplate<DesktopModelReference>((model, _) => model is null ? null : Choice(model))
        };
        var viewport = new ScrollViewer { Content = options, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (imagesOnly)
        {
            var manual = (ImageOptions()["customModels"] as JsonArray ?? []).OfType<JsonValue>()
                .Select(value => value.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var likely = all.Where(model => manual.Contains(model.Prefixed) ||
                ImageModelTerms.Any(term => model.Prefixed.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (likely.Length > 0)
            {
                var showAll = new CheckBox { Name = "ImageShowAll", Content = UiText.Get("Show All Models"),
                    IsChecked = _showAllImageModels, Classes = { "interactionChoice" }, MinHeight = 48,
                    HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 0) };
                showAll.Click += (_, _) =>
                {
                    _showAllImageModels = showAll.IsChecked == true;
                    options.ItemsSource = _showAllImageModels ? all : likely;
                    viewport.Offset = default;
                };
                dialog.Section.Children.Add(showAll);
                options.ItemsSource = _showAllImageModels ? all : likely;
            }
            else if (all.Length == 0)
            {
                var hint = new TextBlock { Text = UiText.Get("Add models above to enable image transcription"),
                    FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
                hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Muted"));
                dialog.Section.Children.Add(hint);
            }
        }
        options.ItemsSource ??= all;
        if (emptyChoice is not null) dialog.Section.Children.Add(Choice(null));
        int extras = dialog.Section.Children.Count - 1;
        void Resize() => viewport.MaxHeight = Math.Max(80, ClientSize.Height - 216 - extras * 72);
        Resize();
        EventHandler<SizeChangedEventArgs> resized = (_, _) => Resize();
        SizeChanged += resized;
        dialog.Section.Children.Add(viewport);
        var cancel = PageDialogAction("Cancel", "CancelImageModel");
        cancel.Click += (_, _) => dialog.Dismiss();
        dialog.Footer.Children.Add(cancel);
        if (add is not null)
        {
            var accept = PageDialogAction("Add", "AddImageModels");
            accept.Click += (_, _) => dialog.Dismiss("add");
            dialog.Footer.Children.Add(accept);
        }
        dialog.Section.Children.Add(dialog.Footer);
        var page = _settingsPage;
        string? result;
        try { result = await OpenPageDialogAsync(dialog, dialog); }
        finally { SizeChanged -= resized; }
        if (!ReferenceEquals(_settingsPage, page)) return;
        if (result == "selected" && picked is not null) choose?.Invoke(picked);
        if (result == "add") add?.Invoke(pending.ToArray());
    }
}
