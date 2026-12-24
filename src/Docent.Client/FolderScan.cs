using System.Text;
using Docent.Core;

namespace Docent;

/// <summary>A file found in a folder.</summary>
/// <param name="Name">Its path within the folder, with '/', in composed characters.</param>
/// <param name="Path">Where it is.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Modified">When it was last modified; null when it cannot be looked at.</param>
internal sealed record FoundFile(string Name, string Path, long Size, DateTime? Modified);

/// <summary>What a folder holds. It is only looked at: nothing in it is opened, and nothing is written.</summary>
/// <param name="Files">Its files by name, over all sub-folders.</param>
/// <param name="Closed">Sub-folders that could not be listed, with '/' at the end, and why.</param>
internal sealed record FolderScan(SortedDictionary<string, FoundFile> Files, SortedDictionary<string, string> Closed)
{
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
    private static readonly string[] Clutter = ["Thumbs.db", "desktop.ini"];

    public static FolderScan Read(string root)
    {
        var scan = new FolderScan(new SortedDictionary<string, FoundFile>(StringComparer.Ordinal), new SortedDictionary<string, string>(StringComparer.Ordinal));
        if (!Directory.Exists(root)) throw DocentException.Invalid("folder_not_found", $"There is no folder '{root}'. Nothing was changed.", "folder");
        scan.Walk(new DirectoryInfo(root), "", [RealPath(new DirectoryInfo(root))]);
        return scan.Closed.TryGetValue("/", out var why)
            ? throw DocentException.Invalid("folder_not_readable", $"The folder '{root}' cannot be listed ({why}). Nothing was changed.", "folder")
            : scan;
    }

    /// <summary>Whether a name lies in a sub-folder that could not be listed.</summary>
    public bool IsInClosed(string name) => Closed.Keys.Any(folder => name.StartsWith(folder, StringComparison.Ordinal));

    private void Walk(DirectoryInfo folder, string prefix, HashSet<string> above)
    {
        FileSystemInfo[] entries;
        try
        {
            entries = folder.GetFileSystemInfos("*", Everything);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Closed[prefix.Length == 0 ? "/" : Rules.UsableDocumentName(prefix.TrimEnd('/')) + "/"] = Why(e);
            return;
        }

        foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (IsIgnored(entry)) continue;
            var name = NameOf(prefix, entry.Name);
            try
            {
                var target = entry.LinkTarget is null ? entry : entry.ResolveLinkTarget(returnFinalTarget: true) ?? entry;
                if (target is DirectoryInfo inner)
                {
                    // A link may lead back to where it is.
                    var real = RealPath(inner);
                    if (above.Contains(real)) continue;
                    Walk(new DirectoryInfo(entry.FullName), prefix + Composed(entry.Name) + "/", [.. above, real]);
                }
                else
                {
                    var file = (FileInfo)target;
                    Files[name] = new FoundFile(name, entry.FullName, file.Length, file.LastWriteTimeUtc);
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                Files[name] = new FoundFile(name, entry.FullName, 0, null);
            }
        }
    }

    /// <summary>A name no other file has and every rule allows.</summary>
    private string NameOf(string prefix, string entry)
    {
        var name = Rules.UsableDocumentName(prefix + Composed(entry));
        if (Files.ContainsKey(name)) name = Rules.UsableDocumentName(prefix + entry);
        for (var n = 2; Files.ContainsKey(name); n++) name = Rules.UsableDocumentName($"{prefix}{Path.GetFileNameWithoutExtension(entry)} ({n}){Path.GetExtension(entry)}");
        return name;
    }

    /// <summary>The name in composed characters: some systems give the same name in two ways. A name that is no valid Unicode stays as it is.</summary>
    private static string Composed(string name) => Rules.HasLoneSurrogate(name) ? name : name.Normalize(NormalizationForm.FormC);

    public static string Why(Exception e) => e switch
    {
        UnauthorizedAccessException => "access is denied",
        FileNotFoundException or DirectoryNotFoundException => "it is not there",
        _ => "the operating system could not read it",
    };

    private static bool IsIgnored(FileSystemInfo entry) =>
        entry.Name.StartsWith('.') || entry.Name.StartsWith("~$", StringComparison.Ordinal)
        || (entry.Attributes != (FileAttributes)(-1) && entry.Attributes.HasFlag(FileAttributes.Hidden))
        || Clutter.Contains(entry.Name, StringComparer.OrdinalIgnoreCase);

    private static string RealPath(DirectoryInfo folder) => folder.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder.FullName;
}
