using Avalonia.Headless.XUnit;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;
using TubeBurn.Infrastructure;
using TubeBurn.App.ViewModels;

namespace TubeBurn.Tests;

public sealed class MacDiscBurnTests
{
    [Fact]
    public async Task BurnAsync_uses_drutil_with_iso_speed_verification_and_ejection_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var workingDirectory = Path.Combine(Path.GetTempPath(), $"tubeburn-mac-burn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        var isoPath = Path.Combine(workingDirectory, "tubeburn.iso");
        await File.WriteAllBytesAsync(isoPath, [0]);
        var calls = new List<(string Executable, IReadOnlyList<string> Arguments)>();
        var service = new DiscBurnService(new CapturingToolRunner(calls));
        var settings = new ProjectSettings(
            VideoStandard.Ntsc,
            DiscMediaKind.Dvd5,
            WriteSpeed: 4,
            OutputDirectory: workingDirectory,
            BurnDevice: "ignored-on-macos");

        try
        {
            var result = await service.BurnAsync(workingDirectory, settings, CancellationToken.None);

            Assert.Equal(DiscBurnOutcome.Succeeded, result.Outcome);
            Assert.All(calls, call => Assert.Equal("/usr/bin/drutil", call.Executable));
            Assert.Equal(2, calls.Count);
            Assert.Equal(["status"], calls[0].Arguments);
            Assert.Equal(["burn", "-speed", "4", "-verify", "-eject", isoPath], calls[1].Arguments);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task External_authoring_bridge_creates_a_dvd_iso_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var workingDirectory = Path.Combine(Path.GetTempPath(), $"tubeburn-mac-author-{Guid.NewGuid():N}");
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "media", "test-video-1.mpg");
        var project = new TubeBurnProject(
            "macOS authoring smoke test",
            new ProjectSettings(VideoStandard.Ntsc, DiscMediaKind.Dvd5, 4, workingDirectory),
            [
                new ChannelProject(
                    "Fixture channel",
                    string.Empty,
                    string.Empty,
                    [new VideoSource("fixture", "Fixture video", string.Empty, TimeSpan.FromSeconds(2), fixturePath, fixturePath)]),
            ]);

        try
        {
            var result = await new ExternalAuthoringBridge().AuthorAsync(
                new DvdBuildRequest(project, workingDirectory),
                CancellationToken.None);

            Assert.Equal(AuthoringResultStatus.Succeeded, result.Status);
            Assert.True(File.Exists(Path.Combine(workingDirectory, "tubeburn.iso")));
            Assert.True(File.Exists(Path.Combine(workingDirectory, "VIDEO_TS", "VIDEO_TS.IFO")));
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public void Burn_backend_selector_shows_drutil_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var viewModel = new MainWindowViewModel();
        viewModel.SetToolStatuses([new ToolAvailability("drutil", true, "/usr/bin/drutil", "Resolved from OS default location.")]);

        var backend = Assert.Single(viewModel.BurnBackends);
        Assert.Equal("Native (drutil)", backend.Label);
        Assert.Equal("Drutil", backend.Value);
        Assert.True(backend.IsEnabled);
        var selectedBackend = Assert.IsType<BackendOption>(viewModel.SelectedBurnBackend);
        Assert.Equal("Drutil", selectedBackend.Value);
    }

    private sealed class CapturingToolRunner(List<(string Executable, IReadOnlyList<string> Arguments)> calls) : IExternalToolRunner
    {
        public Task<ExternalToolRunResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            calls.Add((executablePath, arguments));
            return Task.FromResult(new ExternalToolRunResult(
                0, arguments[0] == "status" ? " Type: DVD-R   Name: /dev/disk4\n Writability: appendable, blank\n" : string.Empty, string.Empty));
        }
    }
}
