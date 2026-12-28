using Avalonia;
using System;
using TubeBurn.Infrastructure;

namespace TubeBurn.App;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        AddToolFoldersToPath();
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

    /// <summary>
    /// TubeBurn and yt-dlp look for ffmpeg and deno there. An app opened from Finder doesn't get the shell's PATH,
    /// and winget's folder is only on the PATH of programs started after the first installation.
    /// </summary>
    private static void AddToolFoldersToPath()
    {
        string[] folders = OperatingSystem.IsMacOS() ? ["/opt/homebrew/bin", "/usr/local/bin", ExternalToolPathResolver.ToolsDirectory]
            : OperatingSystem.IsWindows() ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"), ExternalToolPathResolver.ToolsDirectory]
            : [ExternalToolPathResolver.ToolsDirectory];
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path) && !OperatingSystem.IsWindows())
            path = "/usr/bin:/bin:/usr/sbin:/sbin";
        // Without empty entries, which mean the current folder.
        var known = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, known.Union(folders)));
    }
}
