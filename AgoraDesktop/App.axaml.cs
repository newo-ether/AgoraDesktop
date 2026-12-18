using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AgoraDesktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AgoraFontCollection.Register();
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            window.Lifetime = new DesktopLifetime(window, desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
