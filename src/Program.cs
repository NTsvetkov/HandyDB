using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;

namespace HandyDb;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<HandyApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class HandyApp : Application
{
    public override void Initialize()
    {
        AppSettings.Load();
        Ui.Install(this);
        _ = Task.Run(AccessCache.Sweep);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(desktop.Args?.Contains("--demo") == true);
            WindowPlace.Keep(desktop.MainWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
