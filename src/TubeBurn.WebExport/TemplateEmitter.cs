using System.Reflection;
using System.Text.Json;

namespace TubeBurn.WebExport;

/// <summary>
/// Reads embedded HTML/CSS/JS templates, substitutes the data sentinel with the
/// JSON payload, and writes them to the output directory.
/// </summary>
internal sealed class TemplateEmitter
{
    // Includes the placeholder `null` so the un-substituted template is itself
    // valid JavaScript (loads with data === null) while the emitted output is
    // `window.__tubeburn_data = { ... };`.
    internal const string DataSentinel = "/*__TUBEBURN_DATA__*/null";
    internal const string ProjectNameSentinel = "<!--__PROJECT_NAME__-->";
    internal const string MenuTitleSentinel = "<!--__MENU_TITLE__-->";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        // Default camelCase for JS consumption.
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public void Emit(string outputDirectory, WebDataModel dataModel)
    {
        var json = JsonSerializer.Serialize(dataModel, Options);

        var indexHtml = ReadEmbedded("TubeBurn.WebExport.Templates.index.html")
            .Replace(DataSentinel, json, StringComparison.Ordinal)
            .Replace(ProjectNameSentinel, HtmlEncode(dataModel.ProjectName), StringComparison.Ordinal)
            .Replace(MenuTitleSentinel, HtmlEncode(dataModel.MenuTitle), StringComparison.Ordinal);

        var stylesCss = ReadEmbedded("TubeBurn.WebExport.Templates.styles.css");
        var appJs = ReadEmbedded("TubeBurn.WebExport.Templates.app.js");

        File.WriteAllText(Path.Combine(outputDirectory, "index.html"), indexHtml);
        File.WriteAllText(Path.Combine(outputDirectory, "styles.css"), stylesCss);
        File.WriteAllText(Path.Combine(outputDirectory, "app.js"), appJs);
    }

    private static string ReadEmbedded(string logicalName)
    {
        var assembly = typeof(TemplateEmitter).Assembly;
        using var stream = assembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException(
                $"Embedded resource '{logicalName}' not found. Available: " +
                string.Join(", ", assembly.GetManifestResourceNames()));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string HtmlEncode(string text) =>
        System.Net.WebUtility.HtmlEncode(text ?? string.Empty);
}
