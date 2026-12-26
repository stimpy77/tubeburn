using System.Diagnostics;
using TubeBurn.Domain;
using TubeBurn.DvdAuthoring;

namespace TubeBurn.Infrastructure;

public sealed record ExternalAuthoringPlan(
    ToolAvailability AuthoringTool,
    IReadOnlyList<DvdToolCommand> Commands);

public sealed class ExternalAuthoringBridge : IDvdAuthoringBackend
{
    private readonly DvdauthorProjectFileWriter _projectFileWriter = new();

    public AuthoringBackendKind Kind => AuthoringBackendKind.ExternalBridge;

    public ExternalAuthoringPlan CreatePlan(DvdBuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var settings = request.Project.Settings;
        var projectXmlPath = Path.Combine(request.WorkingDirectory, "project.xml");

        var authoringResolution = ExternalToolPathResolver.Resolve("dvdauthor", settings.ExternalAuthoringToolPath);
        var authoringToolPath = authoringResolution.ResolvedPath;

        var authoringTool = new ToolAvailability(
            "dvdauthor",
            authoringToolPath is not null,
            authoringToolPath,
            authoringResolution.Message);

        var commands = new List<DvdToolCommand>();

        if (authoringToolPath is not null)
        {
            commands.Add(
                new DvdToolCommand(
                    authoringToolPath,
                    ["-x", projectXmlPath],
                    request.WorkingDirectory,
                    "Author VIDEO_TS structure"));

            commands.Add(
                new DvdToolCommand(
                    authoringToolPath,
                    ["-T", "-o", request.WorkingDirectory],
                    request.WorkingDirectory,
                    "Build DVD table of contents"));
        }

        return new ExternalAuthoringPlan(authoringTool, commands);
    }

    public async Task<AuthoringResult> AuthorAsync(DvdBuildRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        Directory.CreateDirectory(request.WorkingDirectory);
        var projectXmlPath = _projectFileWriter.Write(request.Project, request.WorkingDirectory);
        var plan = CreatePlan(request);

        if (!plan.AuthoringTool.IsAvailable)
        {
            return new AuthoringResult(
                Kind,
                AuthoringResultStatus.Failed,
                plan.AuthoringTool.Message,
                [projectXmlPath],
                plan.Commands);
        }

        // Burning uses whatever image is there, so one of an earlier build must not survive.
        var isoPath = Path.Combine(request.WorkingDirectory, "tubeburn.iso");
        File.Delete(isoPath);

        foreach (var command in plan.Commands)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = command.ExecutablePath,
                WorkingDirectory = command.WorkingDirectory,
                UseShellExecute = false,
            };

            // dvdauthor builds without a default video format cannot write the VMGM
            // (disc-level menu) unless one is supplied; project.xml only covers the titleset.
            startInfo.Environment["VIDEO_FORMAT"] =
                request.Project.Settings.Standard == VideoStandard.Ntsc ? "NTSC" : "PAL";

            foreach (var argument in command.Arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start {command.ExecutablePath}.");

            await process.WaitForExitAsync(cancellationToken);

            if (process.ExitCode != 0)
            {
                return new AuthoringResult(
                    Kind,
                    AuthoringResultStatus.Failed,
                    $"{command.Description} failed with exit code {process.ExitCode}.",
                    [],
                    plan.Commands);
            }
        }

        await Task.Run(() => DvdImageWriter.Write(request.WorkingDirectory, isoPath, cancellationToken), cancellationToken);

        return new AuthoringResult(
            Kind,
            AuthoringResultStatus.Succeeded,
            "External authoring bridge completed successfully.",
            [projectXmlPath, Path.Combine(request.WorkingDirectory, "VIDEO_TS"), isoPath],
            plan.Commands);
    }

}
