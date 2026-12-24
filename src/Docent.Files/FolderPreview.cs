using System.Globalization;
using System.Text;

namespace Docent;

/// <summary>What synchronizing would do to one document.</summary>
/// <param name="Outcome">What would happen.</param>
/// <param name="Name">The document's name; a removed one's old name.</param>
/// <param name="RenamedFrom">Its name until now, when it would be renamed.</param>
public sealed record PlannedChange(DocumentOutcome Outcome, string Name, string? RenamedFrom = null)
{
    /// <summary>For example <c>removed oven-manual.pdf</c>.</summary>
    public override string ToString() => $"{Outcome.ToString().ToLowerInvariant()} {(RenamedFrom is null ? "" : $"{RenamedFrom} → ")}{Name}";
}

/// <summary>What synchronizing a folder would do. Nothing has been changed.</summary>
/// <param name="Folder">The folder.</param>
/// <param name="Changes">Every document, also the unchanged ones, by name.</param>
/// <param name="ClosedFolders">Sub-folders that cannot be listed, with '/' at the end. What the collection holds from them would no longer be found.</param>
public sealed record FolderPreview(string Folder, IReadOnlyList<PlannedChange> Changes, IReadOnlyList<string> ClosedFolders)
{
    private const int Listed = 20;

    /// <summary>Files that would become new documents, readable or not.</summary>
    public int Added => Count(DocumentOutcome.Added);

    /// <summary>Documents that would be read again, or could no longer be read.</summary>
    public int Changed => Count(DocumentOutcome.Changed);

    /// <summary>Documents that would only get another name.</summary>
    public int Renamed => Count(DocumentOutcome.Renamed);

    /// <summary>Documents that would stay as they are.</summary>
    public int Unchanged => Count(DocumentOutcome.Unchanged);

    /// <summary>Documents that would be removed.</summary>
    public int Removed => Count(DocumentOutcome.Removed);

    /// <summary>A few lines for people: how much would change, and what, removals first.</summary>
    public override string ToString()
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"""
            preview of {Folder}, nothing changed
              would be: added {Added} · changed {Changed} · renamed {Renamed} · removed {Removed} · unchanged {Unchanged}
            """));
        foreach (var closed in ClosedFolders) text.Append(CultureInfo.InvariantCulture, $"\n    cannot be listed: {closed}");
        var different = Changes.Where(c => c.Outcome != DocumentOutcome.Unchanged).OrderByDescending(c => c.Outcome == DocumentOutcome.Removed).ToList();
        foreach (var change in different.Take(Listed)) text.Append(CultureInfo.InvariantCulture, $"\n    {change}");
        if (different.Count > Listed) text.Append(CultureInfo.InvariantCulture, $"\n    and {different.Count - Listed} more");
        return text.ToString();
    }

    private int Count(DocumentOutcome outcome) => Changes.Count(c => c.Outcome == outcome);
}
