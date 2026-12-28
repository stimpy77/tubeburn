using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using TubeBurn.App;
using TubeBurn.Infrastructure;

namespace TubeBurn.Tests;

public sealed class ToolInstallerTests : IDisposable
{
    private const string YtDlpApi = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    private const string YtDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/download/1/yt-dlp_macos";
    private const string FfmpegSite = "https://ffmpeg.martin-riedl.de/";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"tubeburn-tools-{Guid.NewGuid():N}");
    private readonly Dictionary<string, byte[]> _web = [];
    private readonly FakeRunner _runner = new();

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private ToolInstaller Installer(Architecture architecture = Architecture.Arm64) =>
        new(new HttpClient(new FakeWeb(_web)), _runner, _folder, architecture);

    private Task DownloadAsync(params string[] tools) => Installer().DownloadAsync(tools, new Progress<InstallProgress>(), CancellationToken.None);

    [Fact]
    public async Task Downloads_the_published_files_and_makes_them_runnable()
    {
        PublishYtDlp("new yt-dlp");
        PublishDeno("aarch64", "deno for arm");
        PublishFfmpeg("arm64", "100_9.0", "old");
        PublishFfmpeg("arm64", "200_9.1", "ffmpeg 9.1");
        PublishFfmpeg("amd64", "300_9.1", "for Intel");
        _web[FfmpegSite] = [.. _web[FfmpegSite], .. "/download/macos/arm64/900_N-1-gabc/ffmpeg.zip"u8]; // a daily build
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "yt-dlp"), "outdated");

        await DownloadAsync("yt-dlp", "deno", "ffmpeg");

        Assert.Equal(["deno", "ffmpeg", "yt-dlp"], Directory.GetFileSystemEntries(_folder).Select(Path.GetFileName).Order());
        Assert.Equal("new yt-dlp", File.ReadAllText(Path.Combine(_folder, "yt-dlp")));
        Assert.Equal("deno for arm", File.ReadAllText(Path.Combine(_folder, "deno")));
        Assert.Equal("ffmpeg 9.1", File.ReadAllText(Path.Combine(_folder, "ffmpeg")));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(Path.Combine(_folder, "ffmpeg")).HasFlag(UnixFileMode.UserExecute));

        await Installer(Architecture.X64).DownloadAsync(["ffmpeg"], new Progress<InstallProgress>(), CancellationToken.None);
        Assert.Equal("for Intel", File.ReadAllText(Path.Combine(_folder, "ffmpeg")));
    }

    [Fact]
    public async Task A_download_that_is_not_the_published_one_is_never_installed()
    {
        PublishYtDlp("the real one");
        _web[YtDlpUrl] = "tampered with"u8.ToArray();
        PublishFfmpeg("arm64", "200_9.1", "ffmpeg");
        _web[FfmpegSite + "download/macos/arm64/200_9.1/ffmpeg.zip"] = Zip("ffmpeg", "tampered with");
        _web["https://github.com/justdan96/tsMuxer/releases/download/2.7.0/tsMuxer-2.7.0-mac.zip"] = Zip("tsMuxeR", "tampered with");
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "yt-dlp"), "works");

        foreach (var tool in new[] { "yt-dlp", "ffmpeg", "tsMuxeR" })
            Assert.Contains("wasn't installed", (await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(tool))).Message);

        Assert.Equal("works", File.ReadAllText(Path.Combine(_folder, "yt-dlp")));
        Assert.Single(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public async Task A_release_without_a_checksum_or_from_elsewhere_is_refused()
    {
        _web[YtDlpApi] = Encoding.UTF8.GetBytes($$"""{"assets":[{"name":"yt-dlp_macos","browser_download_url":"{{YtDlpUrl}}","digest":null}]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync("yt-dlp"));
        _web[YtDlpApi] = """{"assets":[{"name":"yt-dlp_macos","browser_download_url":"https://example.com/yt-dlp_macos","digest":"sha256:00"}]}"""u8.ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync("yt-dlp"));
        await Assert.ThrowsAsync<HttpRequestException>(() => DownloadAsync("ffmpeg"));
    }

    [Fact]
    public void Folders_added_to_the_path_come_last_and_only_once() =>
        Assert.Equal(["/a", "/b", "/c"], ExternalToolPathResolver.MergePath(["/a", "/b"], ["/b", "/c", "/c"]));

    [Fact]
    public async Task Homebrew_and_winget_are_asked_for_each_tool()
    {
        var progress = new Progress<InstallProgress>();
        await Installer().InstallWithHomebrewAsync("/brew", ["ffmpeg", "cdrtools"], progress, CancellationToken.None);
        await Installer().InstallWithWingetAsync("winget", ["ffmpeg", "yt-dlp"], _ => false, progress, CancellationToken.None);
        Assert.Equal(["/brew install ffmpeg", "/brew install cdrtools"], _runner.Calls.Take(2));
        Assert.Contains("--exact --id Gyan.FFmpeg", _runner.Calls[2]);
        Assert.Contains("--exact --id yt-dlp.yt-dlp", _runner.Calls[3]);

        // Its yt-dlp package brings ffmpeg along.
        _runner.Calls.Clear();
        await Installer().InstallWithWingetAsync("winget", ["yt-dlp", "ffmpeg"], tool => tool == "ffmpeg" && _runner.Calls.Count > 0, progress, CancellationToken.None);
        Assert.Contains("yt-dlp.yt-dlp", Assert.Single(_runner.Calls));

        _runner.Result = new ExternalToolRunResult(1, "", "Error: no space left");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Installer().InstallWithHomebrewAsync("/brew", ["ffmpeg"], progress, CancellationToken.None));
        Assert.Contains("no space left", error.Message);
    }

    [AvaloniaFact]
    public async Task On_a_Mac_the_user_chooses_between_downloads_and_Homebrew()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        string? homebrew = null;
        var calls = new List<bool>();
        var fail = true;
        var window = new InstallToolsWindow(["yt-dlp", "ffmpeg"], () => homebrew)
        {
            InstallOverride = (withHomebrew, _, _) =>
            {
                calls.Add(withHomebrew);
                return fail ? Task.FromException(new InvalidOperationException("It broke.")) : Task.CompletedTask;
            },
        };
        window.Show();
        var install = window.FindControl<Button>("InstallButton")!;
        var useHomebrew = window.FindControl<RadioButton>("HomebrewChoice")!;
        void Click() => install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal("Install", install.Content);
        useHomebrew.IsChecked = true;
        Assert.Equal("Get Homebrew", install.Content);
        Click();
        Assert.Empty(calls); // only the website was opened

        homebrew = "/opt/homebrew/bin/brew";
        Click();
        Assert.Empty(calls); // the button still said Get Homebrew
        homebrew = null;
        window.FindControl<RadioButton>("DownloadChoice")!.IsChecked = true;
        useHomebrew.IsChecked = true;
        Assert.Equal("Get Homebrew", install.Content);
        homebrew = "/opt/homebrew/bin/brew";
        for (var i = 0; i < 200 && !Equals(install.Content, "Install"); i++)
            await Task.Delay(20);
        Assert.Equal("Install", install.Content); // noticed by itself
        Assert.Empty(calls); // and waits for the user, since Homebrew's installer may still be busy

        Click();
        await Task.Delay(20);
        Assert.Equal([true], calls);
        Assert.True(window.IsVisible);
        Assert.Equal("It broke.", window.FindControl<SelectableTextBlock>("ErrorText")!.Text);

        fail = false;
        window.FindControl<RadioButton>("DownloadChoice")!.IsChecked = true;
        Click();
        await Task.Delay(20);
        Assert.Equal([true, false], calls);
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task Cancel_stops_the_installation_before_the_window_closes()
    {
        var stopped = new TaskCompletionSource();
        var window = new InstallToolsWindow(["ffmpeg"], () => null)
        {
            InstallOverride = async (_, _, cancellationToken) =>
            {
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                finally { await stopped.Task; }
            },
        };
        window.Show();
        window.FindControl<Button>("InstallButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(20);
        Assert.True(window.IsVisible);
        stopped.SetResult();
        await Task.Delay(50);
        Assert.False(window.IsVisible);
    }

    private void PublishYtDlp(string content)
    {
        _web[YtDlpUrl] = Encoding.UTF8.GetBytes(content);
        _web[YtDlpApi] = Release("yt-dlp_macos", YtDlpUrl);
    }

    private void PublishDeno(string architecture, string content)
    {
        var name = $"deno-{architecture}-apple-darwin.zip";
        var url = $"https://github.com/denoland/deno/releases/download/v2/{name}";
        _web[url] = Zip("deno", content);
        _web["https://api.github.com/repos/denoland/deno/releases/latest"] = Release(name, url);
    }

    private void PublishFfmpeg(string architecture, string version, string content)
    {
        var path = $"/download/macos/{architecture}/{version}/ffmpeg.zip";
        var url = FfmpegSite.TrimEnd('/') + path;
        _web[url] = Zip("ffmpeg", content);
        _web[url + ".sha256"] = Encoding.UTF8.GetBytes($"{Hash(_web[url])}  ffmpeg.zip\n");
        _web[FfmpegSite] = [.. _web.GetValueOrDefault(FfmpegSite, []), .. Encoding.UTF8.GetBytes($"<a href=\"{path}\">")];
    }

    private byte[] Release(string name, string url) => Encoding.UTF8.GetBytes(
        $$"""{"assets":[{"name":"other"},{"name":"{{name}}","browser_download_url":"{{url}}","digest":"sha256:{{Hash(_web[url])}}"}]}""");

    private static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static byte[] Zip(string name, string content)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry($"folder/{name}").Open()))
            writer.Write(content);
        return stream.ToArray();
    }

    private sealed class FakeWeb(Dictionary<string, byte[]> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class FakeRunner : IExternalToolRunner
    {
        public List<string> Calls { get; } = [];

        public ExternalToolRunResult Result { get; set; } = new(0, "", "");

        public Task<ExternalToolRunResult> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken)
        {
            Calls.Add($"{executablePath} {string.Join(' ', arguments)}");
            return Task.FromResult(Result);
        }
    }
}
