using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TubeBurn.Infrastructure;

namespace TubeBurn.App;

/// <summary>Installs the tools that TubeBurn misses, in the way the user chooses.</summary>
public partial class InstallToolsWindow : Window
{
    private const string HomebrewSite = "https://brew.sh";

    private readonly IReadOnlyList<string> _tools;
    private readonly Func<string?> _findHomebrew;
    private readonly DispatcherTimer _homebrewTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource _cancellation = new();
    private Task _installing = Task.CompletedTask;
    private bool _openedHomebrewSite;
    private bool _offersHomebrew;

    public InstallToolsWindow() : this([])
    {
    }

    /// <param name="findHomebrew">Where Homebrew is, or null while it isn't installed.</param>
    public InstallToolsWindow(IReadOnlyList<string> tools, Func<string?>? findHomebrew = null)
    {
        InitializeComponent();
        _tools = tools;
        _findHomebrew = findHomebrew ?? ToolInstaller.FindHomebrew;
        HeadingText.Text = $"Install {string.Join(" and ", tools)}?";
        ToolsText.Text = string.Join('\n', tools.Select(static tool => tool switch
        {
            "yt-dlp" => "yt-dlp gets online videos.",
            "ffmpeg" => "ffmpeg converts videos for the disc.",
            "tsMuxeR" => "tsMuxeR puts videos on Blu-ray discs.",
            _ => tool,
        }));
        ChoicePanel.IsVisible = ToolInstaller.CanDownload && tools.Any(ToolInstaller.IsPackaged);
        if (!ToolInstaller.CanDownload)
            ToolsText.Text += "\n\nWindows gets them with its own installer, winget. By installing them, you accept their licences.";
        _homebrewTimer.Tick += (_, _) =>
        {
            if (!InstallButton.IsPressed) // it must not become another button during a click
                ShowChoice();
        };
        ShowChoice();
    }

    /// <summary>Replaces the real installation in tests.</summary>
    internal Func<bool, IProgress<InstallProgress>, CancellationToken, Task>? InstallOverride { get; init; }

    private bool UsesHomebrew => ChoicePanel.IsVisible && HomebrewChoice.IsChecked == true;

    private void OnChoiceChanged(object? sender, RoutedEventArgs e) => ShowChoice();

    private void ShowChoice()
    {
        if (!_installing.IsCompleted)
            return;
        var hasHomebrew = _findHomebrew() is not null;
        // Keep looking, so that the window notices when Homebrew's own installer is done.
        _homebrewTimer.IsEnabled = UsesHomebrew && !hasHomebrew;
        _offersHomebrew = UsesHomebrew && !hasHomebrew;
        InstallButton.Content = _offersHomebrew ? "Get Homebrew" : "Install";
        HomebrewText.Text = hasHomebrew
            ? _openedHomebrewSite ? "Homebrew is here. When its installer says it's finished, choose Install." : "Homebrew also keeps them up to date when you run brew upgrade."
            : _openedHomebrewSite ? "Follow the steps on brew.sh. TubeBurn is waiting for Homebrew." : "It isn't on this Mac yet. TubeBurn opens its website and waits for it.";
    }

    private async void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        if (!_installing.IsCompleted)
            return;
        ErrorText.IsVisible = false;
        if (_offersHomebrew && _findHomebrew() is not null)
        {
            ShowChoice(); // it arrived just now, and installing with it needs a click of its own
            return;
        }
        if (UsesHomebrew && _findHomebrew() is null)
        {
            _openedHomebrewSite = true;
            if (InstallOverride is null && !await Launcher.LaunchUriAsync(new Uri(HomebrewSite)))
                ShowError($"The browser didn't open. Go to {HomebrewSite}.");
            ShowChoice();
            return;
        }

        _homebrewTimer.Stop();
        ChoicePanel.IsEnabled = InstallButton.IsEnabled = false;
        ProgressText.IsVisible = ProgressBar.IsVisible = true;
        ShowProgress(new InstallProgress("Starting"));
        var installed = false;
        try
        {
            _installing = InstallAsync(UsesHomebrew, new Progress<InstallProgress>(ShowProgress), _cancellation.Token);
            await _installing;
            installed = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("Installing tools failed.", ex);
            ShowError(ex.Message);
        }
        if (installed || _cancellation.IsCancellationRequested)
        {
            _installing = Task.CompletedTask;
            Close();
            return;
        }
        ProgressText.IsVisible = ProgressBar.IsVisible = false;
        ChoicePanel.IsEnabled = InstallButton.IsEnabled = true;
        InstallButton.Content = "Try again";
    }

    private Task InstallAsync(bool withHomebrew, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        AppLog.Info($"Installing {string.Join(", ", _tools)} {(withHomebrew ? "with Homebrew" : ToolInstaller.CanDownload ? "by downloading" : "with winget")}.");
        if (InstallOverride is not null)
            return InstallOverride(withHomebrew, progress, cancellationToken);
        return Task.Run(async () =>
        {
            var installer = new ToolInstaller();
            // After a failure, only what is still missing.
            var tools = _tools.Where(static tool => !IsInstalled(tool)).ToList();
            var packaged = tools.Where(ToolInstaller.IsPackaged).ToList();
            if (!ToolInstaller.CanDownload)
            {
                if (packaged.Count > 0)
                    await installer.InstallWithWingetAsync(
                        ToolInstaller.FindWinget() ?? throw new InvalidOperationException("This Windows doesn't have winget. Get \"App Installer\" from the Microsoft Store first."),
                        packaged, IsInstalled, progress, cancellationToken);
                CheckInstalled(tools);
                return;
            }
            var downloads = tools.ToList();
            if (withHomebrew)
            {
                var homebrew = _findHomebrew() ?? throw new InvalidOperationException("Homebrew isn't there any more.");
                await installer.InstallWithHomebrewAsync(homebrew, packaged, progress, cancellationToken);
                downloads.RemoveAll(ToolInstaller.IsPackaged); // Homebrew has no tsMuxeR
            }
            else if (downloads.Contains("yt-dlp") && !ExternalToolPathResolver.Resolve("deno", null).IsAvailable)
            {
                downloads.Insert(0, "deno"); // yt-dlp needs it for YouTube. First, since only yt-dlp is looked for later.
            }
            await installer.DownloadAsync(downloads, progress, cancellationToken);
            CheckInstalled(tools);

            // It has mkisofs, the first choice for making DVD images on a Mac. There is a fallback, so it may fail.
            if (withHomebrew && !ExternalToolPathResolver.Resolve("mkisofs", null).IsAvailable && _findHomebrew() is { } brew)
            {
                try
                {
                    await installer.InstallWithHomebrewAsync(brew, ["cdrtools"], progress, cancellationToken);
                }
                catch (InvalidOperationException ex)
                {
                    AppLog.Warn($"cdrtools could not be installed: {ex.Message}");
                }
            }
        }, cancellationToken);
    }

    private static bool IsInstalled(string tool)
    {
        ExternalToolPathResolver.RefreshPath();
        return ExternalToolPathResolver.Resolve(tool, null).IsAvailable;
    }

    /// <summary>An installer that says it is done isn't enough.</summary>
    private static void CheckInstalled(IEnumerable<string> tools)
    {
        var missing = tools.Where(static tool => !IsInstalled(tool)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"The installation finished, but TubeBurn can't find {string.Join(" and ", missing)}. Restart TubeBurn, or choose the file under Tools in the Advanced view.");
    }

    private void ShowProgress(InstallProgress progress)
    {
        ProgressText.Text = progress.Text;
        ProgressBar.IsIndeterminate = progress.Fraction is null;
        ProgressBar.Value = (progress.Fraction ?? 0) * 100;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_installing.IsCompleted)
            return;
        e.Cancel = true; // closes itself once the installation has stopped
        CancelButton.IsEnabled = false;
        ShowProgress(new InstallProgress("Stopping"));
        _cancellation.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        _homebrewTimer.Stop();
        base.OnClosed(e);
    }
}
