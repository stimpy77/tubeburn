using Avalonia;
using System;

namespace TubeBurn.App;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        AddHomebrewToPath();
        var logPath = AppLog.Initialize();
        AppLog.Info($"App starting. Log file: {logPath}");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                AppLog.Error("Unhandled domain exception.", ex);
            }
            else
            {
                AppLog.Error($"Unhandled domain exception object: {e.ExceptionObject}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Unobserved task exception.", e.Exception);
            e.SetObserved();
        };

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>An app opened from Finder doesn't get the shell's PATH, where yt-dlp looks for ffmpeg and deno.</summary>
    private static void AddHomebrewToPath()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin:/usr/sbin:/sbin";
        var missing = new[] { "/opt/homebrew/bin", "/usr/local/bin" }.Except(path.Split(':'));
        Environment.SetEnvironmentVariable("PATH", string.Join(':', missing.Prepend(path)));
    }
}
