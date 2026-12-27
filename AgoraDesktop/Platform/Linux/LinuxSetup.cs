using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Themes.Fluent;

namespace AgoraDesktop;

// Independent lifetime. Installing and removing the desktop must never open
// production state, start a tray instance, or manage a Filo service.
internal sealed class LinuxSetup : Application
{
    private readonly LinuxUserInstall install;
    private readonly bool remove;
    private readonly string? destination;
    private readonly Mutex instance;
    private const string Usage = "AgoraDesktop --install [--prefix /absolute/folder] [--yes] | --uninstall [--yes]";

    private LinuxSetup(LinuxUserInstall install, bool remove, string? destination, Mutex instance) =>
        (this.install, this.remove, this.destination, this.instance) = (install, remove, destination, instance);

    internal static int? Run(string[] args, Mutex instance)
    {
        if (args.Length == 0 || args[0] is not ("--install" or "--uninstall")) return null;
        bool remove = args[0] == "--uninstall", quiet = false;
        string? prefix = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--yes" && !quiet) quiet = true;
            else if (args[i] == "--prefix" && !remove && prefix == null && i + 1 < args.Length) prefix = args[++i];
            else { Console.Error.WriteLine(Usage); return 2; }
        }
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var target = new LinuxUserInstall(AppContext.BaseDirectory, home, Agora.Storage.DesktopDataPaths.UserDataDirectory);
            if (remove && target.RunFromInstalledCopy(quiet) is int result) return result;
            if (quiet)
            {
                Console.WriteLine(target.Apply(prefix, remove, instance));
                return 0;
            }
            return AppBuilder.Configure(() => new LinuxSetup(target, remove, prefix, instance))
                .UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    public override void Initialize()
    {
        UiText.InitializeLanguage();
        AgoraFontCollection.Register();
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = CreateWindow();
        base.OnFrameworkInitializationCompleted();
    }

    private Window CreateWindow()
    {
        static string T(string key) => UiText.Get(key);
        static Button ActionButton(string text) => new()
        {
            Content = text, MinHeight = 40, MinWidth = 100,
            Padding = new Thickness(16, 6), CornerRadius = new CornerRadius(24),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        string? current = null, error = null;
        try { current = install.Registered(); }
        catch (Exception ex) { error = ex.Message; }
        if (remove && current == null && error == null) error = T("No user installation was found.");
        bool choose = current == null && !remove && error == null;
        string verb = T(remove ? "Uninstall Agora Desktop" : current == null ? "Install Agora Desktop" : "Update Agora Desktop");
        var window = new Window
        {
            Title = verb, Width = 560, MinWidth = 400, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("fonts:Agora#Mi Outfit"), FontSize = 15,
            FlowDirection = UiText.Language == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
        };
        using var logo = AssetLoader.Open(new Uri("avares://AgoraDesktop/Assets/agora.png"));
        window.Icon = new WindowIcon(logo);
        var caption = new TextBlock { Text = verb, FontSize = 26, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock
        {
            Text = error ?? T("Your chats, settings and Filo installation are kept."),
            TextWrapping = TextWrapping.Wrap, MaxLines = 6, Opacity = .82
        };
        var location = new TextBox
        {
            Text = destination ?? current ?? install.DefaultPath, IsReadOnly = !choose, VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 40, CornerRadius = new CornerRadius(12), FlowDirection = FlowDirection.LeftToRight
        };
        var browse = ActionButton(T("Select a folder"));
        browse.IsVisible = choose;
        browse.Click += async (_, _) =>
        {
            try
            {
                var directories = await window.StorageProvider.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions { Title = T("Installation folder"), AllowMultiple = false });
                if (directories.Count > 0 && directories[0].TryGetLocalPath() is string folder)
                    location.Text = Path.Combine(folder, "agora-desktop");
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        var path = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(browse, 1);
        path.Children.Add(location);
        path.Children.Add(browse);
        var apply = ActionButton(verb);
        apply.Classes.Add("accent");
        apply.IsEnabled = error == null;
        apply.IsDefault = true;
        var cancel = ActionButton(T("Cancel"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => window.Close();
        bool busy = false;
        string? completed = null;
        window.Closing += (_, args) => args.Cancel = busy;
        apply.Click += async (_, _) =>
        {
            if (busy) return;
            if (completed != null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(completed, "AgoraDesktop"))
                        { WorkingDirectory = completed, UseShellExecute = false });
                    window.Close();
                }
                catch (Exception ex) { status.Text = ex.Message; }
                return;
            }
            string selected = location.Text ?? "";
            busy = true;
            cancel.IsEnabled = apply.IsEnabled = browse.IsEnabled = location.IsEnabled = false;
            status.Text = T("Working…");
            try
            {
                completed = await Task.Run(() => install.Apply(selected, remove, instance));
                location.Text = completed;
                status.Text = T(remove ? "Agora Desktop was removed." : "Agora Desktop is ready.");
                cancel.Content = T("Close");
                apply.Content = T("Open Agora Desktop");
                apply.IsVisible = !remove;
                browse.IsVisible = false;
                location.IsReadOnly = true;
            }
            catch (Exception ex) { status.Text = ex.Message; }
            finally
            {
                busy = false;
                cancel.IsEnabled = apply.IsEnabled = browse.IsEnabled = location.IsEnabled = true;
            }
        };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 8 };
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        window.Content = new StackPanel
        {
            Margin = new Thickness(28), Spacing = 16,
            Children =
            {
                caption, new TextBlock { Text = AppIdentity.VersionName, Opacity = .72 },
                new TextBlock { Text = T("Installation folder"), FontWeight = FontWeight.SemiBold },
                path, status, actions
            }
        };
        return window;
    }
}
