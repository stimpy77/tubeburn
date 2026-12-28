using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TubeBurn.Infrastructure;

/// <param name="Fraction">How much of a download is done, or null when that isn't known.</param>
public sealed record InstallProgress(string Text, double? Fraction = null);

/// <summary>
/// Installs missing tools: through Homebrew or winget, or by downloading them from their makers into
/// <see cref="ExternalToolPathResolver.ToolsDirectory"/>. Downloads are only used when their published checksum matches.
/// </summary>
public sealed partial class ToolInstaller(HttpClient http, IExternalToolRunner runner, string toolsDirectory, Architecture architecture)
{
    private const string FfmpegSite = "https://ffmpeg.martin-riedl.de/";

    // tsMuxeR is released without checksums, so this is the one version that was checked by hand.
    private const string TsMuxerUrl = "https://github.com/justdan96/tsMuxer/releases/download/2.7.0/tsMuxer-2.7.0-mac.zip";
    private const string TsMuxerSha256 = "fad22071640d839fdd00fe9a9ae31d22cefb9d4088b048702c480685f6e203e2";

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    public ToolInstaller() : this(CreateClient(), new ProcessExternalToolRunner(killOnCancel: true),
        ExternalToolPathResolver.ToolsDirectory, RuntimeInformation.OSArchitecture)
    {
    }

    public static bool CanDownload => OperatingSystem.IsMacOS();

    public static string? FindHomebrew() =>
        new[] { "/opt/homebrew/bin/brew", "/usr/local/bin/brew" }.FirstOrDefault(File.Exists);

    public static string? FindWinget() => ExternalToolPathResolver.Resolve("winget", null).ResolvedPath;

    /// <summary>Whether Homebrew or winget has this tool.</summary>
    public static bool IsPackaged(string tool) => tool is "yt-dlp" or "ffmpeg";

    /// <summary>Whether this computer can get the tool. tsMuxeR's Mac release is for Apple silicon only.</summary>
    public static bool CanInstall(string tool) =>
        IsPackaged(tool) ? CanDownload || OperatingSystem.IsWindows()
            : tool == "tsMuxeR" && CanDownload && RuntimeInformation.OSArchitecture == Architecture.Arm64;

    /// <summary>Throws an <see cref="InvalidOperationException"/> with the tool's own words when it fails.</summary>
    public async Task InstallWithHomebrewAsync(
        string brew, IEnumerable<string> tools, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        foreach (var tool in tools)
        {
            progress.Report(new InstallProgress($"Homebrew is installing {tool}. This can take a few minutes."));
            await RunAsync(brew, ["install", tool], cancellationToken);
        }
    }

    /// <inheritdoc cref="InstallWithHomebrewAsync"/>
    public async Task InstallWithWingetAsync(
        string winget, IEnumerable<string> tools, Func<string, bool> isInstalled, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        foreach (var tool in tools)
        {
            if (isInstalled(tool))
                continue; // yt-dlp brings its own ffmpeg along
            progress.Report(new InstallProgress($"Windows is installing {tool}. This can take a few minutes."));
            await RunAsync(winget,
                ["install", "--exact", "--id", tool == "ffmpeg" ? "Gyan.FFmpeg" : "yt-dlp.yt-dlp", "--source", "winget",
                    "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity"],
                cancellationToken);
        }
    }

    private async Task RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(program, arguments, Path.GetTempPath(), cancellationToken);
        if (result.ExitCode == 0)
            return;
        var lines = (result.StandardError + "\n" + result.StandardOutput)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        throw new InvalidOperationException(string.Join('\n', lines.TakeLast(4).DefaultIfEmpty($"It stopped with code {result.ExitCode}.")));
    }

    /// <summary>
    /// Downloads tools for macOS. Throws <see cref="InvalidOperationException"/>, <see cref="HttpRequestException"/>
    /// or <see cref="IOException"/> when one fails. The tools before it stay installed.
    /// </summary>
    public async Task DownloadAsync(IEnumerable<string> tools, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(toolsDirectory);
        foreach (var tool in tools)
        {
            progress.Report(new InstallProgress($"Looking for {tool}"));
            var download = tool switch
            {
                "yt-dlp" => await FindGitHubAssetAsync(tool, "yt-dlp/yt-dlp", "yt-dlp_macos", cancellationToken),
                "deno" => await FindGitHubAssetAsync(tool, "denoland/deno",
                    $"deno-{(architecture == Architecture.Arm64 ? "aarch64" : "x86_64")}-apple-darwin.zip", cancellationToken),
                "ffmpeg" => await FindFfmpegAsync(cancellationToken),
                "tsMuxeR" => new Download(tool, TsMuxerUrl, TsMuxerSha256, ChecksumIsOfTool: true),
                _ => throw new InvalidOperationException($"TubeBurn can't download {tool}."),
            };
            await InstallAsync(download, progress, cancellationToken);
        }
    }

    /// <param name="ChecksumIsOfTool">Whether the checksum is that of the program inside a zip file instead of the zip file.</param>
    private sealed record Download(string Tool, string Url, string Sha256, bool ChecksumIsOfTool = false);

    private async Task<Download> FindGitHubAssetAsync(string tool, string repository, string assetName, CancellationToken cancellationToken)
    {
        using var release = JsonDocument.Parse(await GetTextAsync($"https://api.github.com/repos/{repository}/releases/latest", cancellationToken));
        if (release.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (Text(asset, "name") == assetName && Text(asset, "browser_download_url") is { } url &&
                    url.StartsWith($"https://github.com/{repository}/", StringComparison.Ordinal) &&
                    Text(asset, "digest") is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal))
                    return new Download(tool, url, digest["sha256:".Length..]);
            }
        }
        throw new InvalidOperationException($"The latest release of {tool} has no download that TubeBurn can check.");

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>ffmpeg itself publishes only its source code. This site builds it for both kinds of Mac.</summary>
    private async Task<Download> FindFfmpegAsync(CancellationToken cancellationToken)
    {
        var listing = await GetTextAsync(FfmpegSite, cancellationToken);
        var folder = architecture == Architecture.Arm64 ? "arm64" : "amd64";
        var path = FfmpegReleasePath().Matches(listing)
            .Where(match => match.Groups["arch"].Value == folder)
            .OrderByDescending(static match => long.Parse(match.Groups["built"].Value))
            .Select(static match => match.Value)
            .FirstOrDefault() ?? throw new InvalidOperationException("The ffmpeg site lists no version for this Mac.");
        var url = new Uri(new Uri(FfmpegSite), path).AbsoluteUri;
        var checksum = (await GetTextAsync(url + ".sha256", cancellationToken)).Split(' ', '\t', '\n')[0];
        return new Download("ffmpeg", url, checksum);
    }

    // Releases are numbered; daily builds start with "N-".
    [GeneratedRegex(@"/download/macos/(?<arch>arm64|amd64)/(?<built>\d{1,18})_\d+(\.\d+)*/ffmpeg\.zip")]
    private static partial Regex FfmpegReleasePath();

    private async Task InstallAsync(Download download, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        using var folder = new PartialFolder(toolsDirectory);
        var file = Path.Combine(folder.FullName, "download");
        await FetchAsync(download, file, progress, cancellationToken);
        if (!download.ChecksumIsOfTool)
            await CheckAsync(download, file, cancellationToken);

        if (download.Url.EndsWith(".zip", StringComparison.Ordinal))
        {
            var program = Path.Combine(folder.FullName, "program");
            using (var archive = ZipFile.OpenRead(file))
            {
                var entry = archive.Entries.FirstOrDefault(entry => entry.Name.Equals(download.Tool, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"The download of {download.Tool} doesn't contain it.");
                entry.ExtractToFile(program);
            }
            file = program;
        }
        if (download.ChecksumIsOfTool)
            await CheckAsync(download, file, cancellationToken);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(file, Path.Combine(toolsDirectory, download.Tool), overwrite: true);
    }

    private static async Task CheckAsync(Download download, string file, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(file);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!actual.Equals(download.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The download of {download.Tool} is damaged or not the published one, so it wasn't installed.");
    }

    private async Task FetchAsync(Download download, string file, IProgress<InstallProgress> progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await http.GetAsync(download.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var target = File.Create(file);
            var buffer = new byte[128 * 1024];
            var (done, reported) = (0L, -1);
            while (await source.ReadAsync(buffer, stall.Token) is var read and > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                stall.CancelAfter(StallTimeout);
                done += read;
                if (length > 0 && (int)(done * 100 / length.Value) is var percent && percent != reported)
                {
                    reported = percent;
                    progress.Report(new InstallProgress($"Downloading {download.Tool}, {length.Value / 1e6:0} MB", percent / 100.0));
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"The download of {download.Tool} stopped. Check the connection and try again.");
        }
    }

    private async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StallTimeout);
        try
        {
            return await http.GetStringAsync(url, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException($"{new Uri(url).Host} doesn't answer. Check the connection and try again.");
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TubeBurn", null)); // GitHub requires one
        return client;
    }
}
