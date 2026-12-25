using System.Globalization;
using System.Text;

namespace Docent;

/// <summary>How a folder is synchronized.</summary>
public sealed class FolderSyncOptions
{
    /// <summary>
    /// Gives a document its attributes, from its name and its text. Without it, documents keep the attributes they
    /// have, and new ones get none. It is asked about every readable document, and everything it gives is checked before
    /// anything is stored: when it breaks a rule, the collection stays as it was.
    /// </summary>
    public Func<string, string, IDictionary<string, object>?>? Attributes { get; init; }

    /// <summary>
    /// Reads every file to compare its content, even when its size and time of modification are the same as before. For
    /// programs that change files and set their times back.
    /// </summary>
    public bool CompareContents { get; init; }

    /// <summary>
    /// Says that the folder the collection mirrors is now at this path. Without it another path is refused, because
    /// everything the new folder does not hold would be removed.
    /// </summary>
    public bool FolderMoved { get; init; }

    /// <summary>
    /// Says that a folder without files is meant to be empty. Without it such a folder is refused when the collection
    /// holds documents from it, because all of them would be removed: a drive that is not connected leaves an empty folder.
    /// </summary>
    public bool FolderEmptied { get; init; }
}

/// <summary>What happened to a document.</summary>
public enum DocumentOutcome
{
    /// <summary>It is new.</summary>
    Added,

    /// <summary>Its content or its attributes are others than before.</summary>
    Changed,

    /// <summary>It has the content of a document that is gone under its old name, and takes its place.</summary>
    Renamed,

    /// <summary>It is as it was.</summary>
    Unchanged,

    /// <summary>Its file is gone, and so is it.</summary>
    Removed,
}

/// <summary>What happened to one document.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Document">The document as it is now; a removed one as it was.</param>
/// <param name="RenamedFrom">Its old name, when it was renamed.</param>
/// <param name="Problem">Why it is not searchable yet, when it is not. Doing the same again finishes the work.</param>
public sealed record DocumentChange(DocumentOutcome Outcome, DocumentInfo Document, string? RenamedFrom = null, string? Problem = null)
{
    /// <summary>For example <c>added oven-manual.pdf · 12 passages · searchable</c>.</summary>
    public override string ToString() => Outcome switch
    {
        DocumentOutcome.Removed => $"removed {Document.Name}",
        DocumentOutcome.Renamed => $"renamed {RenamedFrom} → {Document}",
        _ => $"{Outcome.ToString().ToLowerInvariant()} {Document}",
    } + (Problem is null ? "" : $" · {Problem}");
}

/// <summary>What synchronizing a folder did.</summary>
/// <param name="Folder">The folder.</param>
/// <param name="Changes">Every document, also the unchanged ones, by name.</param>
/// <param name="NotCovered">What could not be read, or only in part: documents, and sub-folders with '/' at the end of their name.</param>
/// <param name="Counts">What the collection holds now.</param>
/// <param name="FilesRead">How many files were opened.</param>
/// <param name="PassagesEmbedded">How many passages the embedding model was given.</param>
public sealed record FolderSyncResult(
    string Folder,
    IReadOnlyList<DocumentChange> Changes,
    IReadOnlyList<DocumentInfo> NotCovered,
    DocumentCounts Counts,
    int FilesRead,
    int PassagesEmbedded)
{
    private const int Listed = 20;

    /// <summary>How many pages a model was asked to read from their pictures. What it has read before is not asked again.</summary>
    public int PagesReadFromPictures { get; init; }

    /// <summary>New documents, readable or not.</summary>
    public int Added => Count(DocumentOutcome.Added);

    /// <summary>Documents whose content or attributes changed.</summary>
    public int Changed => Count(DocumentOutcome.Changed);

    /// <summary>Documents that only have another name.</summary>
    public int Renamed => Count(DocumentOutcome.Renamed);

    /// <summary>Documents that are as they were.</summary>
    public int Unchanged => Count(DocumentOutcome.Unchanged);

    /// <summary>Documents whose file is gone.</summary>
    public int Removed => Count(DocumentOutcome.Removed);

    /// <summary>Why something is not searchable yet, when it is not. Synchronizing again finishes the work without reading the files again.</summary>
    public string? Problem => Changes.FirstOrDefault(c => c.Problem is not null)?.Problem;

    /// <summary>A few lines for people: what changed, what can be searched, and what could not be read.</summary>
    public override string ToString()
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"""
            synced {Folder}
              added {Added} · changed {Changed} · renamed {Renamed} · removed {Removed} · unchanged {Unchanged} — {FilesRead} {(FilesRead == 1 ? "file" : "files")} read, {PassagesEmbedded} {(PassagesEmbedded == 1 ? "passage" : "passages")} embedded{(PagesReadFromPictures == 0 ? "" : $", {PagesReadFromPictures} {(PagesReadFromPictures == 1 ? "page" : "pages")} read from pictures")}
              {Counts.Searchable} of {Counts.Documents} {(Counts.Documents == 1 ? "document" : "documents")} searchable, in {Counts.Passages} {(Counts.Passages == 1 ? "passage" : "passages")}
            """));
        if (Counts.Lagging > 0) text.Append(CultureInfo.InvariantCulture, $"\n  stored, not searchable yet {Counts.Lagging}{(Problem is null ? "" : $" — {Problem}")}");
        if (NotCovered.Count == 0) return text.ToString();
        text.Append(CultureInfo.InvariantCulture, $"\n  not readable, or only in part: {NotCovered.Count}");
        foreach (var document in NotCovered.Take(Listed)) text.Append($"\n    {document.Name}  {document.Reason}  {document.Detail}");
        if (NotCovered.Count > Listed) text.Append(CultureInfo.InvariantCulture, $"\n    and {NotCovered.Count - Listed} more");
        return text.ToString();
    }

    private int Count(DocumentOutcome outcome) => Changes.Count(c => c.Outcome == outcome);
}
