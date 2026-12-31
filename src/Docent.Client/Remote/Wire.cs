using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Docent.Core;

namespace Docent.Remote;

/// <summary>How a docent server and its clients write things down. Both sides use this one definition.</summary>
internal static class Wire
{
    /// <summary>Names the generation of the collection a handle was given for, so that an old handle does not reach a new collection of the same name.</summary>
    public const string CollectionHeader = "Docent-Collection";

    /// <summary>What a server says to an address it does not have. To a client that means that this is not the server it was made for.</summary>
    public const string NoSuchAddress = "no_such_address";

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false), new RawJsonConverter() },
    };

    /// <summary>Normalized values as JSON writes them: one value by itself, several as a list.</summary>
    public static IReadOnlyDictionary<string, object> Values(CollectionRow collection, IReadOnlyDictionary<string, string[]> normalized)
    {
        var lists = Rules.Typed(collection with { Attributes = [.. collection.Attributes.Select(a => a with { Multi = true })] }, normalized);
        return lists.ToDictionary(v => v.Key, v => v.Value is Array { Length: 1 } one && !collection.Attributes.First(a => a.Name == v.Key).Multi ? one.GetValue(0)! : v.Value, StringComparer.Ordinal);
    }

    /// <summary>Values as they came over the wire, with the types the collection declares.</summary>
    public static IReadOnlyDictionary<string, object> Typed(CollectionRow collection, IReadOnlyDictionary<string, object>? values) =>
        Rules.Typed(collection, Rules.Attributes(collection, values, null));
}

/// <summary>A piece of JSON that travels exactly as it was written.</summary>
internal sealed record RawJson(string Text);

internal sealed class RawJsonConverter : JsonConverter<RawJson>
{
    public override RawJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return new RawJson(document.RootElement.GetRawText());
    }

    public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options) => writer.WriteRawValue(value.Text, skipInputValidation: true);
}

/// <summary>A refused request.</summary>
internal sealed record ErrorBody(string Kind, string Rule, string Message, string? Subject, int? Index, bool Retryable)
{
    public static ErrorBody From(DocentException e) => new(JsonNamingPolicy.SnakeCaseLower.ConvertName(e.Kind.ToString()), e.Rule, e.Message, e.Subject, e.Index, e.IsRetryable);

    public DocentException ToException() => new(
        Enum.TryParse<DocentErrorKind>(Kind.Replace("_", "", StringComparison.Ordinal), ignoreCase: true, out var kind) ? kind : DocentErrorKind.Unavailable, Rule, Message, Subject, Index);
}

/// <summary>What a key opens, and what the instance behind it is.</summary>
internal sealed record InstanceBody(string Version, string Namespace, KeyAccess Access, string Store, int Format, EmbeddingSpace EmbeddingSpace, InstanceLimits Limits, int? MaxPassageTokens);

/// <summary>What a key may do in its namespace.</summary>
internal enum KeyAccess
{
    Read,
    Write,
}

internal sealed record DeclareBody(string? Description, IReadOnlyList<AttributeDefinition>? Attributes);

internal sealed record CollectionBody(
    string Id, string Name, string? Description, IReadOnlyList<AttributeDefinition> Attributes, DateTimeOffset CreatedAt,
    long Records, long LaggingRecords, DocumentCounts Documents, bool? Created = null)
{
    public static CollectionBody From(CollectionRow row, RecordCounts records, DocumentCounts? documents, bool? created = null) =>
        new(row.Uid, row.Name, row.Description, row.Attributes, row.CreatedAt, records.Records, records.Lagging, documents ?? DocumentCounts.None, created);

    public CollectionRow ToRow(string ns) => new(Id, ns, Name, Description, Attributes, CreatedAt);
}

internal sealed record CollectionsBody(IReadOnlyList<CollectionBody> Collections);

/// <summary>A record on its way to the server.</summary>
internal sealed record RecordBody(string? Id, string? Text, IReadOnlyDictionary<string, object>? Attributes, RawJson? Anchor, string? SearchText = null);

internal sealed record RecordsBody(IReadOnlyList<RecordBody?>? Records);

internal sealed record PutResultsBody(IReadOnlyList<PutResult> Results);

internal sealed record StoredRecordBody(
    string Id, string Text, IReadOnlyDictionary<string, object> Attributes, RawJson? Anchor, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IndexState Index, double? Score = null, double? RerankScore = null, string? SearchText = null)
{
    public static StoredRecordBody From(StoredRecord r, double? score = null) => new(r.Id, r.Text, r.Attributes, r.Anchor is { } a ? new RawJson(a.Json) : null, r.Version, r.CreatedAt, r.UpdatedAt, r.Index, score, SearchText: r.SearchText);

    public static StoredRecordBody From(SearchHit hit) => From(hit.Record, hit.Score) with { RerankScore = hit.RerankScore };

    public StoredRecord ToRecord(CollectionRow collection) => new(Id, Text, Wire.Typed(collection, Attributes), Anchor is null ? null : Docent.Anchor.Parse(Anchor.Text), Version, CreatedAt, UpdatedAt, Index) { SearchText = SearchText };
}

internal sealed record SearchBody(string? Query, int? Top, IReadOnlyDictionary<string, object>? Where, IReadOnlyDictionary<string, object>? WhereAny, IReadOnlyCollection<string>? Among)
{
    public SearchRequest ToRequest() => new(Query ?? "")
    {
        Top = Top ?? 10,
        Where = Where?.ToDictionary() ?? [],
        WhereAny = WhereAny?.ToDictionary() ?? [],
        Among = Among,
    };
}

internal sealed record RecordHitsBody(IReadOnlyList<StoredRecordBody> Hits, SearchExplanation Explanation);

/// <summary>Where a document is on its way to being found.</summary>
internal enum DocumentState
{
    /// <summary>Its file was accepted and waits for its turn.</summary>
    Queued,

    /// <summary>The text is being taken out of its file.</summary>
    Reading,

    /// <summary>It is stored, but its text is not in the index yet.</summary>
    Stored,

    /// <summary>A search finds it.</summary>
    Searchable,

    /// <summary>It gave no text; the reason says why.</summary>
    NotReadable,
}

/// <summary>
/// A document. While a file is on its way, the state is that of the file; what is there besides describes the document as
/// it is stored until then, and <paramref name="Searchable"/> says whether a search finds that.
/// </summary>
internal sealed record DocumentBody(
    string Name, DocumentState State, string? Reason = null, string? Detail = null, long? Version = null, long? Passages = null, IReadOnlyDictionary<string, object>? Attributes = null,
    long? Size = null, string? Hash = null, string? Reader = null, DateTimeOffset? UpdatedAt = null, bool? Searchable = null, DocumentPages? Pages = null)
{
    public static DocumentBody From(DocumentInfo d) => new(
        d.Name, !d.IsReadable ? DocumentState.NotReadable : d.Index == IndexState.Current ? DocumentState.Searchable : DocumentState.Stored,
        d.Reason, d.Detail, d.Version, d.Passages, d.Attributes, d.Size, d.Hash, d.Reader, d.UpdatedAt, Pages: d.Pages);

    /// <summary>Whether there is a document yet, or only a file on its way.</summary>
    public bool IsStored() => Version is not null;

    /// <summary>The document while another file for it is on its way.</summary>
    public DocumentBody Awaiting(DocumentState state) => this with { State = state, Searchable = State == DocumentState.Searchable };

    public DocumentInfo ToInfo(CollectionRow collection) => new(
        Name, Wire.Typed(collection, Attributes), Passages ?? 0, Reason, Detail, State == DocumentState.Searchable || Searchable == true ? IndexState.Current : IndexState.NotIndexed,
        Version ?? 0, Size ?? 0, Hash, Reader ?? "", UpdatedAt ?? default) { Pages = Pages };
}

/// <summary>The files on their way: how many wait, how many are being worked on, and for how long the first has been waiting.</summary>
internal sealed record QueueBody(long Waiting, long Working, long? OldestWaitingSeconds);

internal sealed record DocumentsBody(IReadOnlyList<DocumentBody> Documents, QueueBody Queue);

/// <summary>A file that was accepted. When it is done, <paramref name="Outcome"/> and <paramref name="Document"/> say what came of it.</summary>
/// <param name="Upload">Its number, to ask about it again.</param>
/// <param name="Name">The document's name.</param>
/// <param name="State">Where it is.</param>
/// <param name="Ahead">How many files of the namespace were there before it and are not done.</param>
/// <param name="Outcome">What happened to the document.</param>
/// <param name="Document">The document as it is now.</param>
/// <param name="Problem">Why it is not searchable yet, when it is stored and is not. The server tries again by itself.</param>
internal sealed record UploadBody(string Upload, string Name, DocumentState State, long? Ahead = null, DocumentOutcome? Outcome = null, DocumentBody? Document = null, string? Problem = null);

/// <summary>A passage; <paramref name="Id"/> is its location, to read it again.</summary>
internal sealed record PassageBody(string Id, DocumentBody Document, string Text, int? Page, IReadOnlyList<string> Headings, int Start, int End, int? Tokens, double? Score = null, double? RerankScore = null, string? ReadBy = null,
    string? Sheet = null, string? Cells = null, string? ColumnHeaders = null, string? HeaderCells = null, int? Slide = null, PassagePart? Part = null, IReadOnlyList<CoveredCell>? CoveredCells = null, IReadOnlyList<ContinuedCell>? MaybeContinuedCells = null)
{
    public static PassageBody From(Passage p, double? score = null) => new(p.Location.ToString(), DocumentBody.From(p.Document), p.Text, p.Page, p.Headings, p.Start, p.End, p.Tokens, score, null, p.ReadBy,
        p.Sheet, p.Cells, p.ColumnHeaders, p.HeaderCells, p.Slide, p.Part == PassagePart.Body ? null : p.Part, p.CoveredCells.Count == 0 ? null : p.CoveredCells, p.MaybeContinuedCells.Count == 0 ? null : p.MaybeContinuedCells);

    public static PassageBody From(PassageHit hit) => From(hit.Passage, hit.Score) with { RerankScore = hit.RerankScore };

    public Passage ToPassage(CollectionRow collection) => new(Document.ToInfo(collection), Text, Page, Headings, Start, End, Tokens, PassageLocation.Parse(Id))
    {
        ReadBy = ReadBy, Sheet = Sheet, Cells = Cells, ColumnHeaders = ColumnHeaders, HeaderCells = HeaderCells, Slide = Slide, Part = Part ?? PassagePart.Body, CoveredCells = CoveredCells ?? [], MaybeContinuedCells = MaybeContinuedCells ?? [],
    };
}

internal sealed record PassageHitsBody(IReadOnlyList<PassageBody> Passages, PassageExplanationBody Explanation);

internal sealed record PassageExplanationBody(
    int VectorCandidates, int KeywordCandidates, int Candidates, int Accepted, long LaggingDocuments, long NotCoveredCount, IReadOnlyList<DocumentBody> NotCovered, FolderState? Folder, EmptyReason EmptyReason, RerankReport? Rerank)
{
    public static PassageExplanationBody From(DocumentSearchExplanation e) => new(
        e.VectorCandidates, e.KeywordCandidates, e.Candidates, e.Accepted, e.LaggingDocuments, e.NotCoveredCount, [.. e.NotCovered.Select(DocumentBody.From)], e.Folder, e.EmptyReason, e.Rerank);

    public DocumentSearchExplanation ToExplanation(CollectionRow collection) => new(
        VectorCandidates, KeywordCandidates, Candidates, Accepted, LaggingDocuments, NotCoveredCount, [.. NotCovered.Select(d => d.ToInfo(collection))], Folder, EmptyReason) { Rerank = Rerank };
}

internal sealed record WindowBody(IReadOnlyList<PassageBody> Passages, int Position, string Text);

internal sealed record StoredDocumentBody(DocumentBody Document, string Text, IReadOnlyList<PassageBody> Passages);

internal sealed record TablesBody(DocumentBody Document, IReadOnlyList<DocumentTable> Tables);

internal sealed record TableQueryBody(string? Sql);

internal sealed record TableAnswerBody(
    DocumentBody Document, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool IsMore, IReadOnlyList<TableSource> MadeFrom, IReadOnlyList<int> TotalRows)
{
    public static TableAnswerBody From(TableAnswer a) => new(DocumentBody.From(a.Document), a.Columns, a.Rows, a.IsMore, a.MadeFrom, a.TotalRows);
}

/// <summary>One step of a client that brings a collection in step with a folder on its side. Each call uses the fields it needs.</summary>
internal sealed record FolderCall(
    string? Id = null, IReadOnlyCollection<string>? Ids = null, string? Name = null, string? To = null, string? Folder = null, long Run = 0,
    FileFacts? File = null, Unread? Why = null, IReadOnlyDictionary<string, object>? Attributes = null);

/// <summary>The answer to a <see cref="FolderCall"/>.</summary>
internal sealed record FolderAnswer(
    string? Folder = null, IReadOnlyDictionary<string, ReaderFacts>? Readers = null, IReadOnlyList<DocumentRow>? Documents = null, long Run = 0, bool Done = false,
    WrittenDocument? Written = null, long Passages = 0, string? Text = null, IReadOnlyDictionary<string, string>? Problems = null, int Embedded = 0, int PicturesRead = 0);
