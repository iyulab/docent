using System.Globalization;

namespace Docent;

/// <summary>A record to put: the text to find, what is known about it, and where it came from.</summary>
/// <param name="Id">The caller's identifier. The same ID replaces the record; another ID is another record.</param>
/// <param name="Text">The text that is searched and returned.</param>
public sealed record DocentRecord(string Id, string Text)
{
    /// <summary>
    /// Further words that help to find the record, such as the headings above it or the header row of its table. They are
    /// searched and reranked together with the text, before it, and are never a part of the text that is returned. Keep them
    /// short: where a model reads only so much of a text, they take their share of it.
    /// </summary>
    public string? SearchText { get; init; }

    /// <summary>
    /// Attribute values by name. Values are strings, numbers, booleans or <see cref="DateTimeOffset"/> (or a date
    /// string with an offset); an attribute declared as multi also takes a sequence of them.
    /// </summary>
    public IDictionary<string, object> Attributes { get; init; } = new Dictionary<string, object>(StringComparer.Ordinal);

    /// <summary>Where in the source the record came from, if known.</summary>
    public Anchor? Anchor { get; init; }
}

/// <summary>How far the search index has followed a stored record.</summary>
public enum IndexState
{
    /// <summary>The current version is in the index.</summary>
    Current,

    /// <summary>An earlier version is in the index: the record is still found, through its earlier text.</summary>
    Lagging,

    /// <summary>The record is stored but has never reached the index, so a search cannot find it yet.</summary>
    NotIndexed,
}

/// <summary>What happened to a record that was put.</summary>
public enum PutOutcome
{
    /// <summary>A new record.</summary>
    Created,

    /// <summary>The record existed and its content changed, so its version went up.</summary>
    Replaced,

    /// <summary>The record already had exactly this content; its version stays.</summary>
    Unchanged,
}

/// <summary>The result of putting one record.</summary>
/// <param name="Id">The record's ID.</param>
/// <param name="Version">The stored version.</param>
/// <param name="Outcome">What happened to the record.</param>
/// <param name="Index">Whether a search finds this version now.</param>
/// <param name="Problem">Why the index is behind, when it is. Putting the same record again, or reconciling, retries it.</param>
public sealed record PutResult(string Id, long Version, PutOutcome Outcome, IndexState Index, string? Problem = null)
{
    /// <summary>Whether sending the same record again can bring the index up to date.</summary>
    public bool IsRetryable => Index != IndexState.Current;

    /// <summary>For example <c>m-0412 v2 replaced · searchable</c>.</summary>
    public override string ToString()
    {
        var state = Index switch
        {
            IndexState.Current => "searchable",
            IndexState.Lagging => "index lagging (still found through the earlier version)",
            _ => "stored, not searchable yet",
        };
        return $"{Id} v{Version} {Outcome.ToString().ToLowerInvariant()} · {state}" + (IsRetryable ? $" · retryable: {Problem}" : "");
    }
}

/// <summary>A stored record, read from the source of truth.</summary>
/// <param name="Id">The record's ID.</param>
/// <param name="Text">The text as it was sent.</param>
/// <param name="Attributes">Attribute values by name; a multi attribute is a list.</param>
/// <param name="Anchor">The anchor exactly as it was sent, or null when there was none.</param>
/// <param name="Version">The version, from 1.</param>
/// <param name="CreatedAt">When the record was first put.</param>
/// <param name="UpdatedAt">When its content last changed.</param>
/// <param name="Index">How far the search index has followed it.</param>
public sealed record StoredRecord(
    string Id,
    string Text,
    IReadOnlyDictionary<string, object> Attributes,
    Anchor? Anchor,
    long Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IndexState Index)
{
    /// <summary>The further words the record is found by, as they were sent, or null when there were none. Do not quote them: the source does not say them here.</summary>
    public string? SearchText { get; init; }

    /// <summary>All the words a search and a reranker judge the record by.</summary>
    internal string Searched => SearchText is null ? Text : $"{SearchText}\n{Text}";
}

/// <summary>A search within one collection.</summary>
/// <param name="Query">What to look for, in words.</param>
public sealed record SearchRequest(string Query)
{
    /// <summary>How many results to return at most.</summary>
    public int Top { get; init; } = 10;

    /// <summary>
    /// Conditions on attributes; all must hold. Several values for a multi attribute mean «has all of them»;
    /// several for an attribute that holds one value mean «is one of them».
    /// </summary>
    public IDictionary<string, object> Where { get; init; } = new Dictionary<string, object>(StringComparer.Ordinal);

    /// <summary>
    /// Further conditions on attributes, which must hold as well: of each attribute's values here one is enough, also for
    /// a multi attribute.
    /// </summary>
    public IDictionary<string, object> WhereAny { get; init; } = new Dictionary<string, object>(StringComparer.Ordinal);

    /// <summary>
    /// Searches only among these: the IDs of records or, for documents, their names. Null searches them all. What is not
    /// there, or no longer, is passed over. At most <see cref="DocentLimits.MaxAmong"/>.
    /// </summary>
    public IReadOnlyCollection<string>? Among { get; init; }
}

/// <summary>One search result. Everything but the score comes from the source of truth.</summary>
/// <param name="Record">The record as it is stored now.</param>
/// <param name="Score">The fused score of both legs, 0 to 1: comparable within one result list only.</param>
public sealed record SearchHit(StoredRecord Record, double Score)
{
    /// <summary>The reranker's score, which the order follows; null when no reranker judged this result. Its scale is the model's own.</summary>
    public double? RerankScore { get; init; }

    /// <summary>The record's ID.</summary>
    public string Id => Record.Id;

    /// <summary>The record's text.</summary>
    public string Text => Record.Text;

    /// <summary>Where in the source the record came from.</summary>
    public Anchor? Anchor => Record.Anchor;

    /// <summary>The record's version.</summary>
    public long Version => Record.Version;

    /// <summary>Whether the record was found through an earlier version of its text.</summary>
    public bool IsLagging => Record.Index != IndexState.Current;

    /// <summary>For example <c>m-0412 (v1) time 00:12:03–00:41:01 — …</c>.</summary>
    public override string ToString() =>
        $"{Id} (v{Version}) {(Anchor is null ? "no anchor" : Anchor.ToString())}{(IsLagging ? " [index lagging]" : "")} — {Text}";
}

/// <summary>Why a search returned nothing.</summary>
public enum EmptyReason
{
    /// <summary>The search returned results.</summary>
    None,

    /// <summary>The collection holds nothing of what was searched for.</summary>
    EmptyCollection,

    /// <summary>The collection is not empty, but nothing has reached the index yet.</summary>
    NothingIndexed,

    /// <summary>Nothing in the collection meets the conditions.</summary>
    NothingMeetsConditions,

    /// <summary>The index returned no candidates.</summary>
    NoCandidates,
}

/// <summary>What the reranker did for a search.</summary>
/// <param name="Model">The reranker's name.</param>
/// <param name="Judged">How many of the first results it put in order.</param>
/// <param name="Problem">Why it did not run, when it did not. The results are then in the order they have without it.</param>
public sealed record RerankReport(string Model, int Judged, string? Problem)
{
    /// <summary>A few words for people.</summary>
    public override string ToString() => Problem is null
        ? string.Create(CultureInfo.InvariantCulture, $"first {Judged} reranked by '{Model}'")
        : $"rerank by '{Model}' did not run: {Problem}";
}

/// <summary>How a search actually ran.</summary>
/// <param name="VectorCandidates">Candidates from the vector leg.</param>
/// <param name="KeywordCandidates">Candidates from the keyword leg.</param>
/// <param name="Candidates">Distinct candidates after fusion.</param>
/// <param name="Accepted">Candidates left after checking them against the source of truth.</param>
/// <param name="LaggingRecords">Records in the collection whose current version is not in the index yet.</param>
/// <param name="EmptyReason">Why there are no results, when there are none.</param>
public sealed record SearchExplanation(
    int VectorCandidates,
    int KeywordCandidates,
    int Candidates,
    int Accepted,
    long LaggingRecords,
    EmptyReason EmptyReason)
{
    /// <summary>The way the search ran. Both legs always run; a leg that cannot run fails the search.</summary>
    public string Mode => Hybrid;

    internal const string Hybrid = "hybrid (vector + keyword)";

    /// <summary>Whether a reranker scored the results.</summary>
    public bool Reranked => Rerank is { Problem: null };

    /// <summary>What the reranker did; null when the connection string names none.</summary>
    public RerankReport? Rerank { get; init; }

    /// <summary>Whether results below a relevance floor were dropped.</summary>
    public bool RelevanceFloorApplied => false;

    /// <summary>One line for people.</summary>
    public override string ToString()
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"ran: {Mode} · {Rerank?.ToString() ?? "no rerank"} · no relevance floor · {Candidates} {(Candidates == 1 ? "candidate" : "candidates")} → {Accepted} after checking against the store · {LaggingRecords} lagging");
        return EmptyReason switch
        {
            EmptyReason.None => line,
            EmptyReason.EmptyCollection => line + " · empty: the collection has no records",
            EmptyReason.NothingIndexed => line + " · empty: no record has reached the index yet",
            EmptyReason.NothingMeetsConditions => line + " · empty: no record meets the conditions",
            _ => line + " · empty: the index returned no candidates",
        };
    }
}

/// <summary>Search results and an account of how they came about.</summary>
/// <param name="Hits">Results, best first.</param>
/// <param name="Explanation">How the search ran.</param>
public sealed record SearchResult(IReadOnlyList<SearchHit> Hits, SearchExplanation Explanation)
{
    /// <summary>The results, one after another, and the explanation.</summary>
    public override string ToString() => string.Join('\n', [.. Hits.Select(h => h.ToString()), Explanation.ToString()]);
}

/// <summary>How far the index has followed the source of truth.</summary>
/// <param name="LaggingRecords">Records whose current version is not in the index.</param>
/// <param name="ExpiredLeases">Records and documents whose loading was started and never finished.</param>
/// <param name="PendingPurges">Deleted collections whose index entries are still to be removed.</param>
/// <param name="LaggingDocuments">Documents whose current version is not in the index.</param>
public sealed record SyncStatus(long LaggingRecords, long ExpiredLeases, long PendingPurges, long LaggingDocuments = 0)
{
    /// <summary>Whether the index holds exactly what the store holds.</summary>
    public bool IsInSync => LaggingRecords == 0 && LaggingDocuments == 0 && PendingPurges == 0;

    /// <summary>One line for people.</summary>
    public override string ToString() => $"{LaggingRecords} lagging{(LaggingDocuments == 0 ? "" : $" · {LaggingDocuments} documents lagging")} · {ExpiredLeases} expired leases · {PendingPurges} pending purges";
}
