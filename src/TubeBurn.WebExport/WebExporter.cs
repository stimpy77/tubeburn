namespace TubeBurn.WebExport;

/// <summary>
/// Orchestrates the full web-export pipeline: load project JSON → plan menu pages →
/// bundle assets → build data model → emit templates with inlined data.
/// </summary>
public sealed class WebExporter
{
    // Windows-invalid filename chars + control chars; whitespace collapsed to '-'.
    private static readonly char[] InvalidFolderChars =
        ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public async Task<WebExportResult> ExportAsync(string projectPath, string outputDirectory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var project = await ProjectJsonLoader.LoadAsync(projectPath, ct).ConfigureAwait(false);

        var folderName = SanitizeFolderName(project.Name) + "-Web";
        var outputPath = Path.Combine(outputDirectory, folderName);
        Directory.CreateDirectory(outputPath);

        var bundler = new AssetBundler(outputPath);
        var builder = new DataModelBuilder(bundler);
        var dataModel = builder.Build(project);

        var emitter = new TemplateEmitter();
        emitter.Emit(outputPath, dataModel);

        var videoCount = dataModel.Sections.Sum(s => s.Videos.Count);
        return new WebExportResult(outputPath, dataModel.Sections.Count, videoCount, bundler.AssetCount);
    }

    internal static string SanitizeFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "TubeBurn-Project";
        var chars = name.Select(c =>
        {
            if (char.IsControl(c)) return '-';
            if (InvalidFolderChars.Contains(c)) return '-';
            if (char.IsWhiteSpace(c)) return '-';
            return c;
        }).ToArray();
        var cleaned = new string(chars).Trim(' ', '.', '-');
        // Collapse runs of '-'
        while (cleaned.Contains("--"))
            cleaned = cleaned.Replace("--", "-");
        return string.IsNullOrEmpty(cleaned) ? "TubeBurn-Project" : cleaned;
    }
}

public sealed record WebExportResult(string OutputPath, int SectionCount, int VideoCount, int AssetCount);
