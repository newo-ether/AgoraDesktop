using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Agora.Execution;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AgoraDesktop;

internal sealed class SettingsModelPicker(IModelLabels settings, ISettingsSurface surface, DesktopSettingsPage page)
{
    private static readonly string[] ImageModelTerms = [
        "dall-e", "dalle", "gpt-image", "imagen", "image-generation", "imagegeneration", "nano-banana", "flash-image",
        "pro-image", "stable-diffusion", "stablediffusion", "stable-image", "stable-cascade", "sdxl", "sd3", "sd-turbo",
        "sd1.5", "sd-1", "sd-2", "sd2.", "flux", "kontext", "midjourney", "niji", "seedream", "seededit", "dreamina",
        "jimeng", "wanx", "wanxiang", "qwen-image", "ernie-vilg", "irag", "hunyuan-image", "hunyuan-dit", "hunyuandit",
        "cogview", "h3-image", "kolors", "ideogram", "recraft", "playground-v", "playgroundai", "photon", "firefly",
        "titan-image", "nova-canvas", "kandinsky", "pixart", "wuerstchen", "deepfloyd", "janus", "hidream", "auraflow",
        "omnigen", "lumina", "step1x", "step-1x", "sana-", "dreamshaper", "juggernaut", "epicrealism", "realistic-vision",
        "pony", "animagine", "illustrious", "noobai"
    ];

    public bool ShowAll { get; set; }

    public Button Row(string name, string? selected, string placeholder, Action click,
        Control? trailing = null, string? placeholderDescription = null, DesktopModelNames? names = null)
    {
        names ??= settings.ReadModelNames();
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
            grid.Children[0].Bind(MaterialIcon.ForegroundProperty, page.GetResourceObservable("EmptyIconInk"));
            labels.Children[0].Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
        }
        var description = (TextBlock)labels.Children[1];
        if (parsed) { description.FontSize = 11; description.LineHeight = 16; description.LetterSpacing = .4; }
        description.Opacity = .6;
        return row;
    }

    public Task SelectAsync(string title, IEnumerable<DesktopModelReference> models, string? selected,
        Action<string> save, IReadOnlySet<string>? imageModels = null, string? emptyChoice = null) =>
        OpenAsync(title, models, selected, save, null, imageModels, emptyChoice);

    public Task AddAsync(string title, IEnumerable<DesktopModelReference> models, Action<string[]> save) =>
        OpenAsync(title, models, null, null, save, null, null);

    private async Task OpenAsync(string title, IEnumerable<DesktopModelReference> models, string? selected,
        Action<string>? choose, Action<string[]>? add, IReadOnlySet<string>? imageModels, string? emptyChoice)
    {
        if (surface.DialogOpen || !surface.IsCurrent(page)) return;
        var dialog = new MaterialPageDialog(UiText.Get(title), surface.ReducedMotion);
        var names = settings.ReadModelNames();
        var all = models.DistinctBy(model => model.Prefixed).ToArray();
        if (imageModels != null || add is not null) all = all.OrderBy(m => m.Prefixed, StringComparer.Ordinal).ToArray();
        var pending = new HashSet<string>(StringComparer.Ordinal);
        string? picked = null;
        Control Choice(DesktopModelReference? model)
        {
            string id = model?.Prefixed ?? "";
            bool active = (selected ?? "") == id && add is null;
            ToggleButton choice;
            if (add is null)
            {
                choice = MaterialModelChoice.Radio(names, "ImageModelChoice", id, active, UiText.Get(emptyChoice ?? ""));
                choice.Click += (_, _) =>
                {
                    if (!choice.IsAttachedToVisualTree() || !dialog.Section.IsHitTestVisible) return;
                    picked = id;
                    dialog.Dismiss("selected");
                };
            }
            else
            {
                choice = MaterialModelChoice.Check(names, "ImageModelChoice", id, pending.Contains(id), surface.ReducedMotion);
                choice.Click += (_, _) =>
                {
                    if (!choice.IsAttachedToVisualTree() || !dialog.Section.IsHitTestVisible) return;
                    if (choice.IsChecked == true) pending.Add(id);
                    else pending.Remove(id);
                };
            }
            return choice;
        }

        var options = new ItemsControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            // A virtualized container briefly has no content while recycling. Only the explicit preference row can be empty.
            ItemTemplate = new FuncDataTemplate<DesktopModelReference>((model, _) => model is null ? null : Choice(model))
        };
        if (imageModels != null)
        {
            var likely = all.Where(model => imageModels.Contains(model.Prefixed) ||
                ImageModelTerms.Any(term => model.Prefixed.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (likely.Length > 0)
            {
                var showAll = new MaterialCheckBox { Name = "ImageShowAll", Content = new TextBlock { Text = UiText.Get("Show All Models"), FontSize = 13, LineHeight = 19, LetterSpacing = .25 },
                    IsChecked = ShowAll, MinHeight = 48,
                    HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 0) };
                showAll.Click += (_, _) =>
                {
                    if (!showAll.IsAttachedToVisualTree() || !surface.IsCurrent(page)) return;
                    ShowAll = showAll.IsChecked == true;
                    options.ItemsSource = ShowAll ? all : likely;
                    options.FindAncestorOfType<ScrollViewer>()?.ScrollToHome();
                };
                dialog.Section.Children.Add(showAll);
                options.ItemsSource = ShowAll ? all : likely;
            }
            else if (all.Length == 0)
            {
                var hint = new TextBlock { Text = UiText.Get("Add models above to enable image transcription"),
                    FontSize = 14, LineHeight = 20, TextWrapping = TextWrapping.Wrap };
                hint.Bind(TextBlock.ForegroundProperty, page.GetResourceObservable("Muted"));
                dialog.Section.Children.Add(hint);
            }
        }
        options.ItemsSource ??= all;
        if (emptyChoice is not null) dialog.Section.Children.Add(Choice(null));
        Button? accept = null;
        if (add is not null)
        {
            accept = MaterialControls.DialogAction("Add", "AddImageModels");
            accept.Click += (_, _) => dialog.Dismiss("add");
        }
        MaterialModelChoice.AddList(dialog, options, "CancelImageModel", accept);
        var result = await surface.ShowAsync(dialog, dialog);
        if (!surface.IsCurrent(page)) return;
        if (result == "selected" && picked is not null) choose?.Invoke(picked);
        if (result == "add") add?.Invoke(pending.ToArray());
    }
}
