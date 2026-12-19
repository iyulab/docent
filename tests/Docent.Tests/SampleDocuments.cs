namespace Docent.Tests;

/// <summary>The sample documents and the manuscripts they were made from.</summary>
internal static class SampleDocuments
{
    public static string Root { get; } = Find();

    public static string Readable => Path.Combine(Root, "readable");

    public static string Unreadable => Path.Combine(Root, "unreadable");

    /// <summary>The lines of a manuscript as they must come out of the document: with the marks taken off, unless the document is the manuscript itself.</summary>
    public static string[] Lines(string name, bool marked) => [.. File.ReadAllLines(Path.Combine(Root, "manuscripts", name + ".txt"))
        .Where(l => l.Length > 0 && l != "[page]")
        .Select(l => !marked ? l : l[0] == '#' ? l.TrimStart('#').Trim() : l[0] == '|' ? string.Join(" | ", l.Trim('|').Split('|').Select(c => c.Trim())) : l)];

    private static string Find()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Docent.slnx"))) return Path.Combine(folder.FullName, "samples", "documents");
        throw new DirectoryNotFoundException("The sample documents are not here.");
    }
}

/// <summary>A folder that goes away with the test.</summary>
internal sealed class TemporaryFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("docent-files-").FullName;

    public string At(string name) => System.IO.Path.Combine(Path, name);

    public void Write(string name, string text)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
        Age(name);
    }

    /// <summary>Makes a file look as if it had been there for a while.</summary>
    public void Age(string name) => File.SetLastWriteTimeUtc(At(name), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(Random.Shared.Next()));

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
