using System.Diagnostics;
using Avalonia.Headless.XUnit;
using TubeBurn.App.ViewModels;
using TubeBurn.BlurayAuthoring;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;
using TubeBurn.Infrastructure;

namespace TubeBurn.Tests;

/// <summary>Covers Blu-ray projects outside the disc format itself: settings, encoding and burning.</summary>
public sealed class BlurayProjectTests
{
    private const string DrutilStatus = """
         Vendor   Product           Rev
         BUFFALO  Optical Drive     1.00

                   Type: BD-R                 Name: /dev/disk4
               Sessions: 0                  Tracks: 0
           Overwritable:   00:00:00         blocks:        0 /   0.00MB /   0.00MiB
             Space Free:  500:00:00         blocks: 12219392 /  25.03GB /  23.31GiB
             Space Used:   00:00:00         blocks:        0 /   0.00MB /   0.00MiB
            Writability: appendable, blank
        """;

    [Fact]
    public void Blank_disc_of_the_right_kind_is_accepted()
    {
        Assert.Null(DiscBurnService.CheckMacDisc(DrutilStatus, isBluray: true, 24_000_000_000));
        Assert.Null(DiscBurnService.CheckMacDisc(DrutilStatus.Replace("BD-R", "DVD-R"), isBluray: false, 1_000_000));
    }

    [Theory]
    [InlineData("BD-R ", "DVD-R", true, 1_000L, "needs a blank Blu-ray")]
    [InlineData("BD-R ", "BD-R ", false, 1_000L, "needs a blank DVD")]
    [InlineData("appendable, blank", "not writable", true, 1_000L, "not blank")]
    [InlineData("appendable, blank", "overwritable", true, 1_000L, "not blank")]
    [InlineData(DrutilStatus, "", true, 1_000L, "could not find a disc burner")]
    [InlineData("BD-R      ", "No Media Inserted", true, 1_000L, "no disc")]
    [InlineData("BD-R ", "BD-R ", true, 25_100_000_000L, "too small")]
    public void Wrong_disc_is_refused_before_burning(string text, string replacement, bool isBluray, long bytes, string expected)
    {
        var problem = DiscBurnService.CheckMacDisc(DrutilStatus.Replace(text, replacement), isBluray, bytes);
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void Probe_reads_rate_duration_and_audio()
    {
        const string output = """
            Input #0, matroska,webm, from 'a.webm':
              Duration: 01:02:03.50, start: -0.007000, bitrate: 1000 kb/s
              Stream #0:0(eng): Video: vp9 (Profile 0), yuv420p(tv, bt709), 1920x1080, SAR 1:1 DAR 16:9, 59.94 fps, 59.94 tbr, 1k tbn (default)
              Stream #0:1(eng): Audio: opus, 48000 Hz, stereo, fltp (default)
            """;
        Assert.Equal(new SourceMediaInfo(59.94, new TimeSpan(0, 1, 2, 3, 500), true), BlurayClipEncoder.ParseProbe(output));
        Assert.Null(BlurayClipEncoder.ParseProbe("a.webm: No such file or directory"));
    }

    [Theory]
    [InlineData(VideoStandard.Ntsc, BlurayPictureFormat.Progressive24, 23.98, 24.0)]
    [InlineData(VideoStandard.Ntsc, BlurayPictureFormat.Interlaced60, 23.98, 30.0)]
    [InlineData(VideoStandard.Ntsc, BlurayPictureFormat.Interlaced60, 60.0)]
    [InlineData(VideoStandard.Pal, BlurayPictureFormat.Interlaced50, 25.0)]
    public void One_picture_format_is_chosen_for_the_whole_disc(VideoStandard standard, BlurayPictureFormat expected, params double[] rates) =>
        Assert.Equal(expected, BlurayClipEncoder.ChooseFormat(rates.Select(rate => new SourceMediaInfo(rate, TimeSpan.Zero, true)), standard));

    [Theory]
    [InlineData(29.97, false)]
    [InlineData(30, false)]
    [InlineData(23.98, true)]
    [InlineData(60, true)]
    public void Only_rates_that_do_not_fit_are_interlaced(double rate, bool interlaced)
    {
        var arguments = string.Join(' ', BlurayClipEncoder.BuildVideoArguments(
            "in.mp4", new SourceMediaInfo(rate, TimeSpan.FromSeconds(9), false), BlurayPictureFormat.Interlaced60, 12000, false, false, "v", "a"));
        Assert.Equal(interlaced, arguments.Contains("interlace=scan=tff"));
        Assert.Equal(interlaced, arguments.Contains(":tff=1"));
        Assert.Equal(!interlaced, arguments.Contains("fake-interlaced=1"));
        Assert.Contains("anullsrc", arguments); // a silent video still gets a sound track
    }

    [AvaloniaFact]
    public void Choosing_bluray_switches_files_and_bitrates_and_survives_saving()
    {
        var model = new MainWindowViewModel();
        model.LoadProject(Project(Path.GetTempPath(), DiscMediaKind.Dvd5, [("a", "")]));
        Assert.EndsWith(".mpg", model.Queue[0].TranscodedPath);

        model.SelectedDiscType = DiscMediaKind.Bd25.DisplayName;
        Assert.EndsWith(".m2ts", model.Queue[0].TranscodedPath);
        Assert.Contains(model.SelectedVideoBitrate, model.VideoBitrates);
        model.SelectedVideoBitrate = "~16 Mbps";

        var saved = model.BuildProject();
        Assert.Equal((DiscMediaKind.Bd25, 16000), (saved.Settings.MediaKind, saved.Settings.VideoBitrateKbps));
        var other = new MainWindowViewModel();
        other.LoadProject(saved);
        Assert.Equal(("Blu-ray 25 GB", "~16 Mbps"), (other.SelectedDiscType, other.SelectedVideoBitrate));
        Assert.EndsWith(".m2ts", other.Queue[0].TranscodedPath);

        other.SelectedDiscType = "DVD-5";
        Assert.EndsWith(".mpg", other.Queue[0].TranscodedPath);
        Assert.Contains(other.SelectedVideoBitrate, other.VideoBitrates);
    }

    /// <summary>The whole path from downloaded files to a disc image. Needs ffmpeg and tsMuxeR; passes trivially without.</summary>
    [Fact]
    public async Task Videos_with_different_frame_rates_become_one_disc()
    {
        var ffmpeg = ExternalToolPathResolver.Resolve("ffmpeg", null).ResolvedPath;
        if (ffmpeg is null || !ExternalToolPathResolver.Resolve("tsMuxeR", null).IsAvailable || !ExternalToolPathResolver.Resolve("yt-dlp", null).IsAvailable)
            return;

        var keep = Environment.GetEnvironmentVariable("TB_KEEP_BLURAY_TEST");
        var directory = keep ?? Directory.CreateTempSubdirectory("tubeburn-bd e2e-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "downloads"));
            var videos = new[] { ("film", "24000/1001"), ("talk", "30"), ("silent", "60"), ("square", "25") };
            await Task.WhenAll(videos.Select(async video =>
            {
                List<string> arguments = ["-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=s={(video.Item1 == "square" ? "640x480" : "1280x720")}:r={video.Item2}:d=3"];
                if (video.Item1 != "silent")
                    arguments.AddRange(["-f", "lavfi", "-i", "sine=440:d=3"]);
                arguments.AddRange(["-pix_fmt", "yuv420p", Path.Combine(directory, "downloads", $"{video.Item1}.mp4")]);
                using var process = Process.Start(ffmpeg, arguments);
                await process.WaitForExitAsync();
                Assert.Equal(0, process.ExitCode);
            }));

            var project = Project(directory, DiscMediaKind.Bd25, [("film", "One"), ("talk", "One"), ("silent", "Two"), ("square", "Two")]);
            new MadeFiles(project.Settings.OutputDirectory).Record(project.Videos.Select(video => video.SourcePath));
            var working = Path.Combine(directory, "work");
            var media = await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None, skipDownload: true);
            Assert.True(media.Succeeded, media.Summary);
            Assert.All(project.Videos, video => Assert.Equal(
                BlurayPictureFormat.Interlaced60, BlurayClipEncoder.ClipAt(video.TranscodedPath).ReadPictureFormat()));

            var written = project.Videos.Select(video => File.GetLastWriteTimeUtc(video.TranscodedPath)).ToList();
            await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None, skipDownload: true);
            Assert.Equal(written, project.Videos.Select(video => File.GetLastWriteTimeUtc(video.TranscodedPath))); // reused

            var result = await new AuthoringBackendSelector().Select(project.Settings)
                .AuthorAsync(new DvdBuildRequest(project, working), CancellationToken.None);
            Assert.True(result.Status == AuthoringResultStatus.Succeeded, result.Summary);
            Assert.Equal(["tubeburn.iso"], Directory.GetFileSystemEntries(working).Select(Path.GetFileName)); // nothing left behind

            // A damaged clip is made again.
            using (var clip = File.OpenWrite(project.Videos[0].TranscodedPath))
                clip.SetLength(6144);
            await new MediaPipelineService().ExecuteAsync(project, working, null, CancellationToken.None, skipDownload: true);
            Assert.True(new FileInfo(project.Videos[0].TranscodedPath).Length > 100_000);

            // Building again in the same place, and stopping halfway, both work.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BlurayAuthoringBackend()
                .AuthorAsync(new DvdBuildRequest(project, working), new CancellationToken(canceled: true)));
            result = await new BlurayAuthoringBackend().AuthorAsync(new DvdBuildRequest(project, working), CancellationToken.None);
            Assert.True(result.Status == AuthoringResultStatus.Succeeded, result.Summary);
            Assert.True(new FileInfo(Path.Combine(working, "tubeburn.iso")).Length > project.Videos.Sum(video => new FileInfo(video.TranscodedPath).Length));
        }
        finally
        {
            if (keep is null)
                Directory.Delete(directory, recursive: true);
        }
    }

    private static TubeBurnProject Project(string directory, DiscMediaKind kind, (string Name, string Channel)[] videos) => new(
        "Blu-ray test",
        new ProjectSettings(VideoStandard.Ntsc, kind, 4, directory, VideoBitrateKbps: kind.IsBluray ? 12000 : 6000,
            PreferExternalAuthoring: false, EndOfVideoAction: TitleEndBehavior.GoToMenu),
        videos.GroupBy(video => video.Channel).Select(channel => new ChannelProject($"Channel {channel.Key}", "", "",
            channel.Select(video => new VideoSource(
                $"https://www.youtube.com/watch?v={video.Name}", $"Video {video.Name}", "", TimeSpan.FromSeconds(3),
                Path.Combine(directory, "downloads", $"{video.Name}.mp4"),
                Path.Combine(directory, "transcoded", $"{video.Name}{(kind.IsBluray ? ".m2ts" : ".mpg")}"))).ToList())).ToList());
}
