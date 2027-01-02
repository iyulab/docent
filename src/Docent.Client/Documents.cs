using System.Globalization;
using System.Text;

namespace Docent;

/// <summary>Why a document, or a part of it, could not be read. The list is closed.</summary>
public static class DocumentReason
{
    /// <summary>docent has no reader for this kind of file.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The file has no content at all.</summary>
    public const string Empty = "empty";

    /// <summary>The file was read, but there is no text in it, only pictures or nothing.</summary>
    public const string NoText = "no_text";

    /// <summary>A password is needed to open it.</summary>
    public const string Encrypted = "encrypted";

    /// <summary>Its author locked the text away from other programs.</summary>
    public const string Restricted = "restricted";

    /// <summary>The content is not what the name says, or is broken.</summary>
    public const string Damaged = "damaged";

    /// <summary>The file is larger than docent can read, about 2 GB.</summary>
    public const string TooLarge = "too_large";

    /// <summary>The operating system did not let docent open the file.</summary>
    public const string UnreadableFile = "unreadable_file";

    /// <summary>The operating system did not let docent look into the folder, so what is there is not known. What lay in it has this reason too.</summary>
    public const string UnreadableFolder = "unreadable_folder";

    /// <summary>All its words are in pictures, and none of them could be read from there now. The next synchronization tries again.</summary>
    public const string PicturesNotRead = "pictures_not_read";

    /// <summary>Some of its pages could not be read, or it hides text, which is left out. The rest is found.</summary>
    public const string Partial = "partial";
}

/// <summary>How far the pages of a document, or the slides of a presentation, were read.</summary>
/// <param name="Count">How many pages it has.</param>
/// <param name="FromPictures">How many of them a model was shown as pictures and read, because the file holds few or no words for them.</param>
/// <param name="ReadBy">The model that read them; null when none did.</param>
/// <param name="Unread">The pages that could not be read, or not wholly, by number.</param>
/// <param name="UnclearLines">How many lines the model saw in the pictures and could not make out. They are left out.</param>
public sealed record DocumentPages(int Count, int FromPictures, string? ReadBy, IReadOnlyList<int> Unread, int UnclearLines)
{
    /// <summary>Whether they are slides. Hidden ones count.</summary>
    public bool AreSlides { get; init; }

    /// <summary>For example <c>3 of 9 pages read from pictures by ocr-ko</c>; empty when none were.</summary>
    public override string ToString() => FromPictures == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
        $"{FromPictures} of {Count} {(AreSlides ? "slide" : "page")}{(Count == 1 ? "" : "s")} read from pictures by {ReadBy}{(UnclearLines == 0 ? "" : $", {UnclearLines} unclear {(UnclearLines == 1 ? "line" : "lines")} left out")}");

    /// <summary>Pages by their numbers, those that follow each other as one stretch: <c>pages 2, 5-9</c>.</summary>
    internal static string Name(IReadOnlyList<int> numbers, bool areSlides = false)
    {
        var stretches = new List<string>();
        for (var i = 0; i < numbers.Count;)
        {
            var first = numbers[i++];
            var last = first;
            while (i < numbers.Count && numbers[i] == last + 1) last = numbers[i++];
            stretches.Add(first == last ? $"{first}" : $"{first}-{last}");
        }

        return $"{(areSlides ? "slide" : "page")}{(numbers.Count == 1 ? "" : "s")} {string.Join(", ", stretches)}";
    }
}

/// <summary>A document as the instance knows it.</summary>
/// <param name="Name">Its name: for a folder's file, the path within the folder, with '/'.</param>
/// <param name="Attributes">Attribute values by name; a multi attribute is a list.</param>
/// <param name="Passages">How many passages it was cut into.</param>
/// <param name="Reason">Why it, or a part of it, could not be read: one of <see cref="DocumentReason"/>, or null.</param>
/// <param name="Detail">The reason in words.</param>
/// <param name="Index">Whether a search finds it now. A document that changed is not found until its new text is in the index.</param>
/// <param name="Version">How often its content has changed, from 1.</param>
/// <param name="Size">The file's size in bytes.</param>
/// <param name="Hash">The SHA-256 of the file's content, or null when it has not been read.</param>
/// <param name="Reader">What read it.</param>
/// <param name="UpdatedAt">When its content last changed here.</param>
public sealed record DocumentInfo(
    string Name,
    IReadOnlyDictionary<string, object> Attributes,
    long Passages,
    string? Reason,
    string? Detail,
    IndexState Index,
    long Version,
    long Size,
    string? Hash,
    string Reader,
    DateTimeOffset UpdatedAt)
{
    /// <summary>How far its pages were read; null for a file without pages, and for one that an earlier version read.</summary>
    public DocumentPages? Pages { get; init; }

    /// <summary>Whether it has text to search, be it only of some pages.</summary>
    public bool IsReadable => Reason is null or DocumentReason.Partial;

    /// <summary>For example <c>oven-manual.pdf · 12 passages · searchable</c> or <c>scan.pdf · no_text — …</c>.</summary>
    public override string ToString()
    {
        var reason = Reason is null ? "" : $" · {Reason} — {Detail}";
        if (!IsReadable) return Name + reason;
        return string.Create(CultureInfo.InvariantCulture, $"{Name} · {Passages} {(Passages == 1 ? "passage" : "passages")} · {(Index == IndexState.Current ? "searchable" : "stored, not searchable yet")}{(Pages is { FromPictures: > 0 } ? $" · {Pages}" : "")}{reason}");
    }
}

/// <summary>Where a passage is. It can be written down as text and read back, also by another program on the same instance.</summary>
/// <param name="DocumentId">The document, whatever it is called now.</param>
/// <param name="Version">The document's version the passage was cut from.</param>
/// <param name="Number">The passage's place among the document's passages, from 1.</param>
public sealed record PassageLocation(string DocumentId, long Version, int Number)
{
    /// <summary>Reads a location from the text <see cref="ToString"/> gives.</summary>
    public static PassageLocation Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Split('/') is [{ Length: > 0 and <= 64 } id, var version, var number]
            && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? new PassageLocation(id, v, n)
            : throw DocentException.Invalid("invalid_location", "This is not the location of a passage. Pass on what a search gave, unchanged.", "location");
    }

    /// <summary>The location as text.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{DocumentId}/{Version}/{Number}");
}

/// <summary>What of a document a passage is.</summary>
public enum PassagePart
{
    /// <summary>What the document itself says.</summary>
    Body,

    /// <summary>A comment somebody put on a cell of a sheet.</summary>
    Comment,

    /// <summary>What the speaker noted for a slide. The audience does not see it.</summary>
    SpeakerNotes,
}

/// <summary>A place in a table that is empty in <see cref="Passage.Text"/> because a merged cell covers it.</summary>
/// <param name="Line">The line of the passage's text, from 1. A row of a table is one line.</param>
/// <param name="Column">Its place among the cells of the row, from 1. The cells of a line are parted by <c> | </c>. A row of a workbook ends with its last cell that says something, so that a place can be past the end of the line.</param>
/// <param name="Text">What the merged cell says; cut off with <c>…</c> after 200 characters.</param>
/// <param name="IsFromAbove">Whether the merged cell begins in a row above, which can be in an earlier passage. Otherwise it begins to the left, in the same row.</param>
/// <param name="Cell">Its address in a workbook, such as <c>A5</c>; null in other documents.</param>
public sealed record CoveredCell(int Line, int Column, string Text, bool IsFromAbove, string? Cell = null);

/// <summary>A place in a table that is empty in <see cref="Passage.Text"/>, at the top of a page where the table seems to go on from the page before. The cell above it may reach down to it, or the place may be empty in the document: the file does not say.</summary>
/// <param name="Line">The line of the passage's text, from 1. A row of a table is one line.</param>
/// <param name="Column">Its place among the cells of the row, from 1.</param>
/// <param name="Above">What stands above it at the end of the page before; cut off with <c>…</c> after 200 characters.</param>
public sealed record ContinuedCell(int Line, int Column, string Above);

/// <summary>A passage of a document, in the document's own words, unless <see cref="ReadBy"/> says that a model read them from a picture.</summary>
/// <param name="Document">The document it is in.</param>
/// <param name="Text">The words, exactly as they were taken out of the file or as the model read them.</param>
/// <param name="Page">The page, from 1, in formats that have pages. A passage never runs over a page break.</param>
/// <param name="Headings">The headings above it, outermost first.</param>
/// <param name="Start">Its first character within the document's text.</param>
/// <param name="End">After its last character.</param>
/// <param name="Tokens">Its length in the embedding model's tokens, when the model can count them.</param>
/// <param name="Location">Its location, to read it and its surroundings again.</param>
public sealed record Passage(DocumentInfo Document, string Text, int? Page, IReadOnlyList<string> Headings, int Start, int End, int? Tokens, PassageLocation Location)
{
    /// <summary>
    /// The model that read these words from the picture of the page; null when they are the file's own. A model can misread:
    /// look at the page before relying on a number.
    /// </summary>
    public string? ReadBy { get; init; }

    /// <summary>The sheet of a workbook it is on.</summary>
    public string? Sheet { get; init; }

    /// <summary>Its cells on the sheet, as the program that shows it names them: <c>A4:D8</c>, or <c>B6</c>.</summary>
    public string? Cells { get; init; }

    /// <summary>What stands above its columns, such as <c>No. | Valve | Checked by</c>. It is searched with the passage and is no part of <see cref="Text"/>. Null when docent found no row of headers.</summary>
    public string? ColumnHeaders { get; init; }

    /// <summary>Where the headers stand: <c>A3:D3</c>.</summary>
    public string? HeaderCells { get; init; }

    /// <summary>
    /// The places in its tables that are empty because a merged cell covers them, in order. What holds for the merged cell holds there too.
    /// An empty place in a row that is neither among them nor in <see cref="MaybeContinuedCells"/> is empty in the document.
    /// </summary>
    public IReadOnlyList<CoveredCell> CoveredCells { get; init; } = [];

    /// <summary>The empty places at the top of a page to which a cell of the page before may reach. Only a PDF file leaves this open: it draws a table anew on each page. Do not say of them that the document leaves them empty.</summary>
    public IReadOnlyList<ContinuedCell> MaybeContinuedCells { get; init; } = [];

    /// <summary>The slide of a presentation it is on, from 1, counting hidden ones. A passage never runs over to another slide.</summary>
    public int? Slide { get; init; }

    /// <summary>Whether it is the document's text, a comment on a cell or a speaker's note.</summary>
    public PassagePart Part { get; init; }

    /// <summary>Where it is, for people: <c>page 3, 2. Curing (chars 402–530)</c>, <c>page 2 · read from a picture by ocr-ko</c>, <c>sheet Valves, A4:D8</c> or <c>slide 3, speaker notes</c>.</summary>
    public string Place
    {
        get
        {
            if (ReadBy is not null) return string.Create(CultureInfo.InvariantCulture, $"{(Slide is null ? "page" : "slide")} {Slide ?? Page} · read from a picture by {ReadBy}");
            if (Sheet is not null) return $"sheet {Sheet}, {(Part == PassagePart.Comment ? "comment on " : "")}{Cells}";
            var parts = new List<string>(2);
            if (Page is { } page) parts.Add(string.Create(CultureInfo.InvariantCulture, $"page {page}"));
            if (Slide is { } slide) parts.Add(string.Create(CultureInfo.InvariantCulture, $"slide {slide}"));
            if (Part == PassagePart.SpeakerNotes) parts.Add("speaker notes");
            if (Headings.Count > 0) parts.Add(string.Join(" > ", Headings));
            var span = string.Create(CultureInfo.InvariantCulture, $"chars {Start}–{End}");
            return parts.Count == 0 ? span : $"{string.Join(", ", parts)} ({span})";
        }
    }

    /// <summary>The document and the place, then the words.</summary>
    public override string ToString() => $"{Document.Name}, {Place}{(ReadBy is null ? "" : $" — check the {(Slide is null ? "page" : "slide")} before you rely on a number")}{(ColumnHeaders is null ? "" : $"\n  under: {ColumnHeaders}   ({HeaderCells})")}\n  {Text.Replace("\n", "\n  ", StringComparison.Ordinal)}";
}

/// <summary>Passages read again by location.</summary>
/// <param name="Passages">The passage and its neighbours, in the document's order.</param>
/// <param name="Position">Where in <paramref name="Passages"/> the one asked for is.</param>
/// <param name="Text">The document's text from the first of them to the last, with what lies between.</param>
public sealed record PassageWindow(IReadOnlyList<Passage> Passages, int Position, string Text)
{
    /// <summary>The passage that was asked for.</summary>
    public Passage Passage => Passages[Position];
}

/// <summary>A document with its whole text.</summary>
/// <param name="Info">What is known about it.</param>
/// <param name="Text">The text taken out of the file, which passages are slices of. What was read from pictures comes after it.</param>
/// <param name="Passages">Its passages, in order.</param>
public sealed record StoredDocument(DocumentInfo Info, string Text, IReadOnlyList<Passage> Passages);

/// <summary>How far a collection's documents follow the folder they come from.</summary>
/// <param name="Folder">The folder.</param>
/// <param name="FinishedAt">When a synchronization last ran to its end; null when none has yet.</param>
/// <param name="IsUnfinished">Whether a later one was started and has not ended: it is running, or it was interrupted.</param>
public sealed record FolderState(string Folder, DateTimeOffset? FinishedAt, bool IsUnfinished)
{
    /// <summary>For example <c>last synced 2026-04-12 09:00 +09:00</c>.</summary>
    public override string ToString()
    {
        var finished = FinishedAt is { } at ? "last synced " + at.ToLocalTime().ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture) : "never synced to the end";
        return IsUnfinished ? finished + " · a synchronization is unfinished (running or interrupted)" : finished;
    }
}

/// <summary>How a search of documents ran, and what it could not cover.</summary>
/// <param name="VectorCandidates">Candidates from the vector leg.</param>
/// <param name="KeywordCandidates">Candidates from the keyword leg.</param>
/// <param name="Candidates">Distinct candidates after fusion.</param>
/// <param name="Accepted">Candidates left after checking them against the source of truth.</param>
/// <param name="LaggingDocuments">Documents that are stored but not searchable yet.</param>
/// <param name="NotCoveredCount">How many documents could not be read, or only in part.</param>
/// <param name="NotCovered">These documents, by name; the first hundred when there are more.</param>
/// <param name="Folder">How far the documents follow their folder; null when they were put one by one.</param>
/// <param name="EmptyReason">Why there are no results, when there are none.</param>
public sealed record DocumentSearchExplanation(
    int VectorCandidates,
    int KeywordCandidates,
    int Candidates,
    int Accepted,
    long LaggingDocuments,
    long NotCoveredCount,
    IReadOnlyList<DocumentInfo> NotCovered,
    FolderState? Folder,
    EmptyReason EmptyReason)
{
    private const int Named = 10;

    /// <summary>What the reranker did; null when the connection string names none.</summary>
    public RerankReport? Rerank { get; init; }

    /// <summary>A few lines for people. What the search could not see is always among them.</summary>
    public override string ToString()
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"ran: {SearchExplanation.Hybrid} · {Rerank?.ToString() ?? "no rerank"} · no relevance floor · {Candidates} {(Candidates == 1 ? "candidate" : "candidates")} → {Accepted} after checking against the store"));
        text.Append(EmptyReason switch
        {
            EmptyReason.None => "",
            EmptyReason.EmptyCollection => " · empty: the collection has no documents",
            EmptyReason.NothingIndexed when LaggingDocuments == 0 => " · empty: no document could be read",
            EmptyReason.NothingIndexed => " · empty: no document is searchable yet",
            EmptyReason.NothingMeetsConditions => " · empty: no document meets the conditions",
            _ => " · empty: the index returned no candidates",
        });
        if (LaggingDocuments > 0)
            text.Append(CultureInfo.InvariantCulture, $"\nnot searchable yet: {LaggingDocuments} {(LaggingDocuments == 1 ? "document" : "documents")}");
        if (NotCoveredCount > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nnot covered: {NotCoveredCount} could not be read, or only in part — ").AppendJoin(", ", NotCovered.Take(Named).Select(d => $"{d.Name}{(d is { IsReadable: true, Pages: { Unread: { Count: > 0 } unread, AreSlides: var areSlides } } ? $" {DocumentPages.Name(unread, areSlides)}" : "")} ({d.Reason})"));
            if (NotCoveredCount > Named) text.Append(CultureInfo.InvariantCulture, $" and {NotCoveredCount - Math.Min(Named, NotCovered.Count)} more");
        }

        if (Folder is not null) text.Append('\n').Append(Folder);
        return text.ToString();
    }
}

/// <summary>A found passage with its score.</summary>
/// <param name="Passage">The passage, read from the source of truth.</param>
/// <param name="Score">
/// The fused score of both legs, 0 to 1: comparable within one result list only. Rows of a workbook that have the code a
/// question asks about in a cell of their own stand first, whatever their score.
/// </param>
public sealed record PassageHit(Passage Passage, double Score)
{
    /// <summary>The reranker's score, which the order follows after the rows named above; null when no reranker judged this passage. Its scale is the model's own.</summary>
    public double? RerankScore { get; init; }

    /// <summary>The passage with its place in front.</summary>
    public override string ToString() => Passage.ToString();
}

/// <summary>Found passages and an account of how they came about.</summary>
/// <param name="Hits">Passages with their scores, best first.</param>
/// <param name="Explanation">How the search ran and what it could not cover.</param>
public sealed record DocumentSearchResult(IReadOnlyList<PassageHit> Hits, DocumentSearchExplanation Explanation)
{
    /// <summary>The passages, best first.</summary>
    public IReadOnlyList<Passage> Passages { get; } = [.. Hits.Select(h => h.Passage)];

    /// <summary>The passages, one after another, and the explanation.</summary>
    public override string ToString() => string.Join('\n', [.. Hits.Select(h => h.ToString()), Explanation.ToString()]);
}

/// <summary>What a collection holds in documents.</summary>
/// <param name="Documents">All documents, readable or not.</param>
/// <param name="Searchable">Those a search finds now.</param>
/// <param name="Lagging">Those that are stored but not searchable yet.</param>
/// <param name="NotCovered">Those that could not be read, or only in part, and folders that could not be opened.</param>
/// <param name="Passages">Passages a search finds now.</param>
/// <param name="Folder">How far they follow their folder; null when they were put one by one.</param>
public sealed record DocumentCounts(long Documents, long Searchable, long Lagging, long NotCovered, long Passages, FolderState? Folder)
{
    internal static DocumentCounts None { get; } = new(0, 0, 0, 0, 0, null);

    /// <summary>One line for people.</summary>
    public override string ToString()
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{Documents} {(Documents == 1 ? "document" : "documents")} · {Passages} {(Passages == 1 ? "passage" : "passages")} searchable · {Lagging} not searchable yet · {NotCovered} not readable, or only in part");
        return Folder is null ? line : $"{line} · {Folder}";
    }
}
