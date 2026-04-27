using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace RaspberryPhoto;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var wnd = new MainWindow();
            wnd.WindowState = Avalonia.Controls.WindowState.FullScreen;

            desktop.MainWindow = wnd;
        }

        base.OnFrameworkInitializationCompleted();
    }
}