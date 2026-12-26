using System.Diagnostics;

namespace TubeBurn.Infrastructure;

public sealed record ExternalToolRunResult(int ExitCode, string StandardOutput, string StandardError);

public interface IExternalToolRunner
{
    Task<ExternalToolRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken);
}

/// <param name="killOnCancel">Ends the tool on cancellation instead of leaving it running. Never use this for burning.</param>
public sealed class ProcessExternalToolRunner(bool killOnCancel = false) : IExternalToolRunner
{
    public async Task<ExternalToolRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{executablePath}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (killOnCancel)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already ended */ }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new ExternalToolRunResult(process.ExitCode, stdout, stderr);
    }
}
