namespace TubeBurn.WebExport;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 1 || args[0] is "-h" or "--help" or "/?")
        {
            Console.Error.WriteLine("Usage: TubeBurn.WebExport <project.json> [outputDirectory]");
            Console.Error.WriteLine();
            Console.Error.WriteLine("  <project.json>     Path to a tubeburn project JSON file.");
            Console.Error.WriteLine("  [outputDirectory]  Where to write the exported folder. Defaults to the");
            Console.Error.WriteLine("                     project JSON's directory.");
            return 1;
        }

        var projectPath = Path.GetFullPath(args[0]);
        if (!File.Exists(projectPath))
        {
            Console.Error.WriteLine($"Project file not found: {projectPath}");
            return 2;
        }

        var outputDir = args.Length >= 2
            ? Path.GetFullPath(args[1])
            : Path.GetDirectoryName(projectPath) ?? Environment.CurrentDirectory;

        try
        {
            var exporter = new WebExporter();
            var result = await exporter.ExportAsync(projectPath, outputDir).ConfigureAwait(false);
            Console.WriteLine($"Exported to: {result.OutputPath}");
            Console.WriteLine($"  {result.SectionCount} section(s), {result.VideoCount} video(s), {result.AssetCount} asset file(s).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Export failed: {ex.Message}");
            Console.Error.WriteLine(ex);
            return 3;
        }
    }
}
