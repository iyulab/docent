namespace Docent;

/// <summary>The files docent reads.</summary>
public static class DocentFiles
{
    /// <summary>The kinds of file that are read, by the end of their name.</summary>
    public static IReadOnlyList<string> Extensions { get; } = [".pdf", ".docx", ".doc", ".hwpx", ".hwp", ".md", ".markdown", ".txt"];
}
