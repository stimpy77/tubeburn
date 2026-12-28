using System.Text.Json;

namespace TubeBurn.Infrastructure;

/// <summary>
/// Remembers which files TubeBurn made in an output folder. The user chooses that folder and it may hold
/// anything (in a home folder, "downloads" is the user's own Downloads), so only files listed here are ever deleted.
/// </summary>
public sealed class MadeFiles(string outputDirectory)
{
    public const string ListName = ".tubeburn-files.json";

    private static readonly Lock Gate = new();

    private sealed record Entry(long Length, DateTime Written);

    private readonly string _root = Path.GetFullPath(string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetTempPath() : outputDirectory);

    private string ListPath => Path.Combine(_root, ListName);

    /// <summary>Call after making a file. Files outside the output folder are not tracked.</summary>
    public void Record(params IEnumerable<string> paths)
    {
        lock (Gate)
        {
            var entries = Load();
            var before = entries.Count;
            var changed = false;
            foreach (var path in paths)
            {
                var file = new FileInfo(path);
                var name = Path.GetRelativePath(_root, file.FullName);
                if (!file.Exists || Path.IsPathRooted(name) || name.StartsWith("..", StringComparison.Ordinal))
                    continue;
                entries[name] = new Entry(file.Length, file.LastWriteTimeUtc);
                changed = true;
            }
            if (changed || entries.Count != before)
                Save(entries);
        }
    }

    /// <summary>Moves finished files here, except where the user has put or changed a file, and returns the moved ones.</summary>
    public IReadOnlyList<string> MoveIn(IEnumerable<string> finished, string directory)
    {
        var moved = new List<string>();
        foreach (var file in finished)
        {
            var target = Path.Combine(directory, Path.GetFileName(file));
            if (File.Exists(target) && !IsOwn(target))
                continue;
            File.Move(file, target, overwrite: true);
            moved.Add(target);
        }
        Record(moved);
        return moved;
    }

    /// <summary>Whether TubeBurn made this file and nothing has changed it since.</summary>
    public bool IsOwn(string path)
    {
        lock (Gate)
        {
            var file = new FileInfo(path);
            return file.Exists && Load().TryGetValue(Path.GetRelativePath(_root, file.FullName), out var entry)
                && file.Length == entry.Length && file.LastWriteTimeUtc == entry.Written;
        }
    }

    /// <summary>Deletes the files TubeBurn made in a subfolder, except any that were changed since or are in use as originals.</summary>
    public int Delete(string subfolder, IReadOnlySet<string> originals)
    {
        lock (Gate)
        {
            var entries = Load();
            var deleted = 0;
            var realRoot = RealPath(_root);
            var emptied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, entry) in entries.Where(pair => pair.Key.StartsWith(subfolder + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToList())
            {
                var file = new FileInfo(Path.Combine(_root, name));
                var real = RealPath(file.FullName);
                // A link leads to a file that is not TubeBurn's, even if it is a copy of one that was.
                if (originals.Contains(real) || real != Path.Combine(realRoot, name))
                    continue;
                if (file.Exists && file.Length == entry.Length && file.LastWriteTimeUtc == entry.Written)
                {
                    file.Delete();
                    deleted++;
                    var parts = name.Split(Path.DirectorySeparatorChar);
                    if (parts.Length > 2)
                        emptied.Add(Path.Combine(_root, parts[0], parts[1]));
                }
                entries.Remove(name);
            }
            foreach (var directory in emptied)
                RemoveIfEmpty(new DirectoryInfo(directory));
            Save(entries);
            return deleted;
        }
    }

    /// <summary>The path with links to other folders followed, so that two names of one file compare equal.</summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var real = Path.GetPathRoot(full)!;
        foreach (var part in full[real.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, part);
            try
            {
                FileSystemInfo info = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
                real = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? real;
            }
            catch (IOException)
            {
                // Keep the name as it is.
            }
        }
        return real;
    }

    private static void RemoveIfEmpty(DirectoryInfo directory)
    {
        if (!directory.Exists || directory.LinkTarget is not null)
            return;
        foreach (var child in directory.GetDirectories())
            RemoveIfEmpty(child);
        if (!directory.EnumerateFileSystemInfos().Any())
            directory.Delete();
    }

    private Dictionary<string, Entry> Load()
    {
        try
        {
            return File.Exists(ListPath)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(ListPath)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return []; // files that are not known are kept
        }
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        if (entries.Count == 0)
            File.Delete(ListPath);
        else
            File.WriteAllText(ListPath, JsonSerializer.Serialize(entries));
    }
}

/// <summary>A folder of its own for unfinished files, so that an interrupted step never leaves one that looks finished.</summary>
public sealed class PartialFolder : IDisposable
{
    public PartialFolder(string parent)
    {
        FullName = Path.Combine(parent, $".partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(FullName);
    }

    public string FullName { get; }

    public void Dispose()
    {
        try { Directory.Delete(FullName, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* left behind, but harmless */ }
    }
}
