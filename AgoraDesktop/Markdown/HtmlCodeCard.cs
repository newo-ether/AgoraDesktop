using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AgoraDesktop;

internal sealed class HtmlCodeCard : Border
{
    internal const int Radius = 24;
    private const string Expand = "M5 5h5v2H7v3H5zm9 0h5v5h-2V7h-3zm3 9h2v5h-5v-2h3zM5 14h2v3h3v2H5z";
    private readonly string _value;
    private readonly MarkdownView _owner;
    private readonly int _end;
    private readonly ScrollViewer _source;
    private readonly Button _run, _sourceMode, _full, _copy, _save, _more;
    private readonly StackPanel _body;
    private bool _preview;
    private HtmlCanvas? _canvas;
    private Window? _dialog;

    public HtmlCodeCard(MarkdownView owner, int end, bool auto, string value, TextBlock label, Button copy, ScrollViewer source)
    {
        Name = "MarkdownCodeBlock";
        CornerRadius = new CornerRadius(Radius);
        ClipToBounds = true;
        Margin = new Thickness(0, 8);
        this.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainerLow"));
        _value = value;
        _owner = owner;
        _end = end;
        _preview = auto;
        _source = source;
        _copy = copy;
        _run = Action(UiText.Get("Run"), RoundedIcons.PlayArrow, () => Toggle(true), emphasized: true);
        _sourceMode = Action(UiText.Get("Source"), RoundedIcons.Code, () => Toggle(false), emphasized: true);
        _save = Action(UiText.Get("Save HTML"), RoundedIcons.Download, () => _ = Save(this));
        _full = Action(UiText.Get("Full Screen"), Expand, Fullscreen);
        _more = Action(UiText.Get("More"), RoundedIcons.MoreVert, More);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 0) };
        var actions = new WrapPanel { MaxWidth = 160, Children = { _run, _sourceMode, _copy, _full, _save, _more } };
        Grid.SetColumn(actions, 1);
        header.Children.Add(label);
        header.Children.Add(actions);
        _body = new StackPanel { Children = { header, source } };
        Child = _body;
        AttachedToVisualTree += (_, _) => { owner.HtmlChanged += Refresh; Refresh(); };
        DetachedFromVisualTree += (_, _) => { owner.HtmlChanged -= Refresh; _dialog?.Close(); };
        Refresh();
        void Toggle(bool preview)
        {
            _preview = preview;
            Refresh();
        }
    }

    private void Refresh()
    {
        string markdown = _owner.Source;
        bool streaming = _owner.IsStreaming;
        bool searching = _owner.HtmlSearchActive;
        int next = _end + 1;
        while (next < markdown.Length && markdown[next] is ' ' or '\t') next++;
        bool complete = next == markdown.Length ? !streaming :
            next < markdown.Length && markdown[next] is '\r' or '\n';
        bool preview = complete && !searching && _preview;
        _run.IsVisible = complete && !preview;
        _run.IsEnabled = !searching;
        _more.IsVisible = _save.IsVisible = complete;
        _full.IsVisible = _sourceMode.IsVisible = preview;
        _source.IsVisible = _copy.IsVisible = !preview;
        if (preview && _canvas == null)
        {
            _canvas = new HtmlCanvas(_value, _owner.HtmlImages) { Height = 360 };
            _body.Children.Add(_canvas);
        }
        else if (!preview && _canvas != null)
        {
            _dialog?.Close();
            _body.Children.Remove(_canvas);
            _canvas = null;
        }
    }

    private static Button Action(string label, string path, Action callback, bool emphasized = false)
    {
        var icon = new MaterialIcon { Width = 20, Height = 20, Data = StreamGeometry.Parse(path) };
        icon.Bind(MaterialIcon.ForegroundProperty, icon.GetResourceObservable(emphasized ? "Primary" : "Muted"));
        var button = MaterialControls.IconButton("Html" + label.Replace(" ", ""), UiText.Get(label), icon, 40);
        button.Click += (_, e) => { e.Handled = true; callback(); };
        return button;
    }

    private void More()
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window)
            window.OpenHtmlMenu(_more, _canvas == null ? null : _canvas.Reload, _value);
    }

    private void Fullscreen()
    {
        if (_dialog != null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var canvas = new HtmlCanvas(_value, _owner.HtmlImages);
        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var shell = new Border
        {
            Child = panel, CornerRadius = new CornerRadius(Radius), ClipToBounds = true, Margin = new Thickness(8)
        };
        shell.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceContainerLow"));
        var dialog = _dialog = new Window
        {
            ShowInTaskbar = false, WindowState = WindowState.FullScreen, Content = shell,
            Width = owner.ClientSize.Width, Height = owner.ClientSize.Height,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Title = "HTML", RequestedThemeVariant = owner.ActualThemeVariant
        };
        // Owned windows have their own resource scope. Carry the actual user palette,
        // including custom and AMOLED colors, into the browser and its toolbar.
        void SyncTheme(object? sender, EventArgs e)
        {
            dialog.RequestedThemeVariant = owner.ActualThemeVariant;
            foreach (var role in DesktopPalette.RoleNames)
                if (this.TryFindResource(role, owner.ActualThemeVariant, out var brush)) dialog.Resources[role] = brush;
        }
        SyncTheme(owner, EventArgs.Empty);
        owner.ActualThemeVariantChanged += SyncTheme;
        dialog.Bind(Window.BackgroundProperty, this.GetResourceObservable("Surface"));
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0), Children =
        {
            Action(UiText.Get("Reload"), RoundedIcons.Refresh, canvas.Reload),
            Action(UiText.Get("Save HTML"), RoundedIcons.Download, () => _ = Save(dialog)),
            Action(UiText.Get("Close"), ChatIcons.Close, () => dialog.Close())
        } };
        panel.Children.Add(actions);
        Grid.SetRow(canvas, 1);
        panel.Children.Add(canvas);
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Closed += (_, _) =>
        {
            owner.ActualThemeVariantChanged -= SyncTheme;
            _dialog = null;
        };
        if (owner is not MainWindow { FeedbackReducedMotion: true })
            AnimateFullscreen(dialog, shell, canvas);
        _ = dialog.ShowDialog(owner);
        dialog.Activate();
    }

    private static void AnimateFullscreen(Window dialog, Border shell, HtmlCanvas canvas)
    {
        var scale = new ScaleTransform();
        shell.RenderTransform = scale;
        shell.RenderTransformOrigin = RelativePoint.Center;
        canvas.Transition(true);
        bool closing = false, closed = false, finish = false;
        double progress = 0;
        void Paint(double t)
        {
            progress = t;
            double eased = t * t * (3 - 2 * t);
            shell.Opacity = eased;
            scale.ScaleX = scale.ScaleY = .966 + .034 * eased;
        }
        Paint(0);
        dialog.Closed += (_, _) => closed = true;
        dialog.Opened += (_, _) =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Frame(TimeSpan _)
            {
                if (closed || closing) return;
                Paint(Math.Min(1, clock.Elapsed.TotalMilliseconds / 190));
                if (progress < 1) dialog.RequestAnimationFrame(Frame);
                else canvas.Transition(false);
            }
            dialog.RequestAnimationFrame(Frame);
        };
        dialog.Closing += async (_, e) =>
        {
            if (finish || closed || e.CloseReason != WindowCloseReason.WindowClosing) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            await canvas.CaptureForTransitionAsync().WaitAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (closed) return;
            canvas.Transition(true);
            var start = progress;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Frame(TimeSpan _)
            {
                if (closed || finish) return;
                Paint(Math.Max(0, start - clock.Elapsed.TotalMilliseconds / 165));
                if (progress > 0) dialog.RequestAnimationFrame(Frame);
                else { finish = true; dialog.Close(); }
            }
            dialog.RequestAnimationFrame(Frame);
            // Minimized or occluded windows may stop producing frames entirely.
            await Task.Delay(300);
            if (!closed && !finish) { finish = true; dialog.Close(); }
        };
    }

    private async Task Save(Control owner)
    {
        if (TopLevel.GetTopLevel(owner) is not { } top) return;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("Save HTML"), SuggestedFileName = "preview.html", DefaultExtension = "html",
                FileTypeChoices = [new("HTML") { Patterns = ["*.html"] }]
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(_value));
        }
        catch (Exception)
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window) window.HtmlExportFailed();
        }
    }
}

public partial class MainWindow
{
    internal bool HtmlOccluded => (ActiveOverlay != null && ActiveOverlay != _moreMenu) || ConversationSwitching;
    internal bool HtmlMenuVisible => _moreMenu != null || _viewport?.ReadingOverlayVisible == true;
    internal void HtmlExportFailed() => Notice(UiText.Get("Could not export HTML"));

    internal void OpenHtmlMenu(Control anchor, Action? reload, string value)
    {
        var share = new MaterialMenuItem("HtmlShare", UiText.Get("Share HTML"), ShareGeometry, async () =>
        {
            var dialog = new MaterialPageDialog(UiText.Get("Share HTML"), ReducedMotion);
            var source = new MaterialPlainTextField { IsReadOnly = true, AcceptsReturn = true, Text = value, MaxHeight = 320 };
            var close = MaterialControls.DialogAction("Close", "CloseHtmlShare");
            var copy = MaterialControls.DialogAction("Copy", "CopyHtmlShare");
            copy.Click += async (_, _) =>
            {
                try
                {
                    if (Clipboard == null) throw new InvalidOperationException();
                    await CopyHtmlFileAsync(value);
                    Notice(UiText.Get("Copied"));
                }
                catch (Exception) { Notice(UiText.Get("Copy failed")); }
            };
            dialog.Section.Children.Add(source);
            dialog.Footer.Children.Add(close);
            dialog.Footer.Children.Add(copy);
            dialog.Section.Children.Add(dialog.Footer);
            close.Click += (_, _) => dialog.Dismiss();
            await OpenPageDialogAsync(dialog, close);
        });
        if (reload == null) OpenMessageMenu(anchor, [share]);
        else OpenMessageMenu(anchor, [new("HtmlReload", UiText.Get("Reload"), RoundedIcons.Refresh, reload), share]);
    }

    internal async Task CopyHtmlFileAsync(string value)
    {
        if (Clipboard is not { } clipboard) throw new InvalidOperationException();
        var folder = Directory.CreateTempSubdirectory("Agora-HTML-");
        string path = Path.Combine(folder.FullName, "preview.html");
        try
        {
            await File.WriteAllTextAsync(path, value);
            var file = await StorageProvider.TryGetFileFromPathAsync(new Uri(path)) ?? throw new IOException();
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            await clipboard.SetDataAsync(transfer);
            _ = ReleaseHtmlFileAsync(path, folder, clipboard, transfer);
        }
        catch { RemoveHtmlFile(path, folder); throw; }
    }

    private async Task ReleaseHtmlFileAsync(string path, DirectoryInfo folder, IClipboard clipboard, IAsyncDataTransfer transfer)
    {
        void Cleanup(object? sender, EventArgs e) => RemoveHtmlFile(path, folder);
        Closed += Cleanup;
        try
        {
            // Compare only the object we own. Never fetch another application's clipboard.
            while (IsVisible)
            {
                await Task.Delay(1000);
                if (!ReferenceEquals(transfer, await clipboard.TryGetInProcessDataAsync())) break;
            }
        }
        catch (Exception) { /* Clipboard may become unavailable at log-out. */ }
        finally
        {
            Closed -= Cleanup;
            RemoveHtmlFile(path, folder);
        }
    }

    private static void RemoveHtmlFile(string path, DirectoryInfo folder)
    {
        try { File.Delete(path); folder.Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
