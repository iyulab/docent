using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>What programs do with the namespace their key belongs to.</summary>
internal sealed class NamespaceApi(LocalInstance instance, Gate gate, Intake intake, UploadStore uploads, long maxUpload)
{
    private const string One = "/v1/collections/{collection}";
    private const int LongestWait = 60;

    /// <summary>How far the index follows what is stored, and what is on its way.</summary>
    internal sealed record SyncBody(long LaggingRecords, long LaggingDocuments, long ExpiredLeases, long PendingPurges, bool IsInSync, QueueBody Queue);

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1", async (HttpContext context) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Read);
            await context.AnswerAsync(new InstanceBody(DocentServer.Version, key.Namespace, key.Access, instance.Core.Store.Kind, instance.Core.Facts.Format, instance.Space, instance.Limits, instance.MaxPassageTokens));
        });
        app.MapGet("/v1/sync", async (HttpContext context) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Read);
            await context.AnswerAsync(await SyncBodyAsync(key.Namespace, context.RequestAborted));
        });
        app.MapPost("/v1/sync", async (HttpContext context) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Write);
            var result = await instance.ReconcileAsync(context.RequestAborted);
            var status = await StatusAsync(key.Namespace, context.RequestAborted);
            await context.AnswerAsync(new ReconcileResult(status, status.IsInSync ? null : result.Problem));
        });

        app.MapGet("/v1/collections", async (HttpContext context) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Read);
            var ct = context.RequestAborted;
            var rows = await instance.Core.Store.ListCollectionsAsync(key.Namespace, ct);
            var records = await instance.Core.Store.CountCollectionsAsync(key.Namespace, ct);
            var documents = await instance.Core.Store.Documents.CountAsync(null, ct);
            await context.AnswerAsync(new CollectionsBody([.. rows.Select(r => CollectionBody.From(r, records.GetValueOrDefault(r.Uid), documents.GetValueOrDefault(r.Uid)))]));
        });
        app.MapPut(One, async (HttpContext context, string collection) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Write);
            var ct = context.RequestAborted;
            var body = context.Request.ContentLength == 0 ? new DeclareBody(null, null) : await context.JsonAsync<DeclareBody>();
            var (row, created) = await instance.EnsureAsync(key.Namespace, collection, body.Description, body.Attributes ?? [], ct);
            await context.AnswerAsync(await BodyAsync(row, created, ct), created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });
        On(HttpMethods.Get, One, KeyAccess.Read, async (context, row, ct) => await context.AnswerAsync(await BodyAsync(row, null, ct)));
        app.MapDelete(One, async (HttpContext context, string collection) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Write);
            Rules.Confirmation(collection, context.Request.Query["confirm"]);
            await intake.DeleteCollectionAsync(await instance.GetCollectionAsync(key.Namespace, collection, context.RequestAborted), collection, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        On(HttpMethods.Get, One + "/sync", KeyAccess.Read, async (context, row, ct) => await context.AnswerAsync(await instance.SyncStatusAsync(row, ct)));

        On(HttpMethods.Post, One + "/records", KeyAccess.Write, async (context, row, ct) =>
        {
            var body = await context.JsonAsync<RecordsBody>();
            var results = await instance.PutAsync(row, [.. (body.Records ?? []).Select(r => r is null ? null! : new DocentRecord(r.Id!, r.Text!)
            {
                SearchText = r.SearchText,
                Attributes = r.Attributes?.ToDictionary() ?? [],
                Anchor = r.Anchor is null ? null : Anchor.Parse(r.Anchor.Text),
            })], ct);
            await context.AnswerAsync(new PutResultsBody(results));
        });
        On(HttpMethods.Post, One + "/records/search", KeyAccess.Read, async (context, row, ct) =>
        {
            var found = await instance.SearchAsync(row, (await context.JsonAsync<SearchBody>()).ToRequest(), ct);
            await context.AnswerAsync(new RecordHitsBody([.. found.Hits.Select(h => StoredRecordBody.From(h))], found.Explanation));
        });
        On(HttpMethods.Get, One + "/records/{**id}", KeyAccess.Read, async (context, row, ct) =>
            await context.AnswerAsync(StoredRecordBody.From(await instance.GetAsync(row, context.Tail("/records/"), ct) ?? throw NoRecord())));
        On(HttpMethods.Delete, One + "/records/{**id}", KeyAccess.Write, async (context, row, ct) =>
        {
            if (!await instance.DeleteAsync(row, context.Tail("/records/"), ct)) throw NoRecord();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });

        On(HttpMethods.Get, One + "/documents", KeyAccess.Read, async (context, row, ct) =>
        {
            // The queue first: a file that is done in between is still counted, and not told to be on its way beside an empty queue.
            var queue = Queue(await uploads.LineAsync(row.Namespace, ct));
            await context.AnswerAsync(new DocumentsBody(await DocumentsAsync(row, ct), queue));
        });
        On(HttpMethods.Post, One + "/documents/search", KeyAccess.Read, async (context, row, ct) =>
        {
            var found = await instance.SearchDocumentsAsync(row, (await context.JsonAsync<SearchBody>()).ToRequest(), ct);
            await context.AnswerAsync(new PassageHitsBody([.. found.Hits.Select(h => PassageBody.From(h))], PassageExplanationBody.From(found.Explanation)));
        });
        On(HttpMethods.Put, One + "/documents/{**name}", KeyAccess.Write, async (context, row, ct) =>
        {
            var name = context.Tail("/documents/");
            Rules.DocumentName(name);
            var (content, attributes) = await context.FileAsync(maxUpload);
            var normalized = Rules.DocumentAttributes(row, name, attributes ?? new Dictionary<string, object>());
            await AnswerUploadAsync(context, row, await intake.AcceptAsync(row, name, normalized, content, ct));
        });
        On(HttpMethods.Get, One + "/uploads/{id}", KeyAccess.Read, async (context, row, _) => await AnswerUploadAsync(context, row, (string)context.GetRouteValue("id")!));
        On(HttpMethods.Get, One + "/documents/{**name}", KeyAccess.Read, async (context, row, ct) =>
        {
            var name = context.Tail("/documents/");
            if (context.Request.Query["include"] == "text")
            {
                var document = await instance.GetDocumentAsync(row, name, ct) ?? throw NoDocument();
                await context.AnswerAsync(new StoredDocumentBody(DocumentBody.From(document.Info), document.Text, [.. document.Passages.Select(p => PassageBody.From(p))]));
                return;
            }

            await context.AnswerAsync(await DocumentAsync(row, name, ct) ?? throw NoDocument());
        });
        On(HttpMethods.Delete, One + "/documents/{**name}", KeyAccess.Write, async (context, row, ct) =>
        {
            var name = context.Tail("/documents/");
            Rules.ListedName(name);
            if (!await intake.DeleteAsync(row, name, ct)) throw NoDocument();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        On(HttpMethods.Get, One + "/passages/{**id}", KeyAccess.Read, async (context, row, ct) =>
        {
            var window = await instance.ReadPassageAsync(row, PassageLocation.Parse(context.Tail("/passages/")), context.Whole("before") ?? 0, context.Whole("after") ?? 0, ct);
            await context.AnswerAsync(new WindowBody([.. window.Passages.Select(p => PassageBody.From(p))], window.Position, window.Text));
        });
        On(HttpMethods.Get, One + "/tables/{**name}", KeyAccess.Read, async (context, row, ct) =>
        {
            var found = await instance.ListTablesAsync(row, context.Tail("/tables/"), ct);
            await context.AnswerAsync(new TablesBody(DocumentBody.From(found.Document), found.Tables));
        });
        On(HttpMethods.Post, One + "/tables/{**name}", KeyAccess.Read, async (context, row, ct) =>
            await context.AnswerAsync(TableAnswerBody.From(await instance.QueryTablesAsync(row, context.Tail("/tables/"), (await context.JsonAsync<TableQueryBody>()).Sql ?? "", ct))));

        void On(string method, string pattern, KeyAccess needed, Func<HttpContext, CollectionRow, CancellationToken, Task> answer) =>
            app.MapMethods(pattern, [method], async (HttpContext context, string collection) =>
            {
                var row = await CollectionAsync(instance, gate, context, collection, needed);
                Turns.WorkFor(row.Namespace);
                await answer(context, row, context.RequestAborted);
            });
    }

    /// <summary>The collection a request names, within the namespace of its key.</summary>
    public static async Task<CollectionRow> CollectionAsync(LocalInstance instance, Gate gate, HttpContext context, string name, KeyAccess needed)
    {
        var key = await gate.EnterAsync(context, needed).ConfigureAwait(false);
        var row = await instance.GetCollectionAsync(key.Namespace, name, context.RequestAborted).ConfigureAwait(false);
        return context.Request.Headers[Wire.CollectionHeader] is [{ Length: > 0 } generation] && generation != row.Uid ? throw Rules.MissingCollection(name) : row;
    }

    public static QueueBody Queue(LineFacts line) =>
        new(line.Waiting, line.Working, line.OldestReceivedAt is { } oldest ? Math.Max(0, (long)(DateTimeOffset.UtcNow - oldest).TotalSeconds) : null);

    private static DocentException NoRecord() => DocentException.Missing("record_not_found", "There is no such record in this collection.", "id");

    private static DocentException NoDocument() => DocentException.Missing("document_not_found", "There is no such document in this collection.", "name");

    /// <summary>Says how far a file is: at once or, with «wait», when it is done or that many seconds have passed.</summary>
    private async Task AnswerUploadAsync(HttpContext context, CollectionRow row, string id)
    {
        var ct = context.RequestAborted;
        var upload = await intake.WaitAsync(row.Uid, id, TimeSpan.FromSeconds(Math.Clamp(context.Whole("wait") ?? 0, 0, LongestWait)), ct).ConfigureAwait(false)
            ?? throw DocentException.Missing("upload_not_found", "There is no such upload: it was done a while ago, or the document was deleted before it was read.", "upload");
        if (upload.State != UploadState.Done)
        {
            await context.AnswerAsync(new UploadBody(id, upload.Name, StateOf(upload), await uploads.CountAheadAsync(row.Namespace, id, ct).ConfigureAwait(false)), StatusCodes.Status202Accepted).ConfigureAwait(false);
            return;
        }

        var (outcome, problem) = Intake.ResultOf(upload);
        var document = await instance.Core.Documents.Store.FindAsync(row.Uid, upload.Name, ct).ConfigureAwait(false)
            ?? throw DocentException.NotAvailable("document_changed", $"The document '{upload.Name}' was deleted while it was being stored. Store it again.", subject: upload.Name);
        var body = DocumentBody.From(document.Present(row));
        await context.AnswerAsync(new UploadBody(id, upload.Name, body.State, null, FolderSync.OutcomeOf(outcome), body, problem)).ConfigureAwait(false);
    }

    private static DocumentState StateOf(UploadRow upload) => upload.State switch
    {
        UploadState.Queued => DocumentState.Queued,
        UploadState.Reading => DocumentState.Reading,
        _ => DocumentState.Stored,
    };

    /// <summary>The documents of a collection by name, with the files that are on their way.</summary>
    private async Task<IReadOnlyList<DocumentBody>> DocumentsAsync(CollectionRow row, CancellationToken ct)
    {
        // The files first: one that is done in between shows as the document it became.
        var open = await uploads.ListOpenAsync(row.Uid, ct).ConfigureAwait(false);
        var documents = (await instance.ListDocumentsAsync(row, ct).ConfigureAwait(false)).Select(DocumentBody.From).ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (var upload in open) documents[upload.Name] = Awaiting(documents.GetValueOrDefault(upload.Name), upload);
        return [.. documents.Values.OrderBy(d => d.Name, StringComparer.Ordinal)];
    }

    private async Task<DocumentBody?> DocumentAsync(CollectionRow row, string name, CancellationToken ct)
    {
        Rules.ListedName(name);
        var open = (await uploads.ListOpenAsync(row.Uid, ct).ConfigureAwait(false)).LastOrDefault(u => u.Name == name);
        var stored = await instance.Core.Documents.Store.FindAsync(row.Uid, name, ct).ConfigureAwait(false) is { } found ? DocumentBody.From(found.Present(row)) : null;
        return open is null ? stored : Awaiting(stored, open);
    }

    /// <summary>A document with a file on its way. Once the text is stored, the document itself says how far it is.</summary>
    private static DocumentBody Awaiting(DocumentBody? stored, UploadRow upload) =>
        stored is null ? new DocumentBody(upload.Name, StateOf(upload)) : upload.State == UploadState.Indexing ? stored : stored.Awaiting(StateOf(upload));

    private async Task<SyncBody> SyncBodyAsync(string ns, CancellationToken ct)
    {
        var queue = Queue(await uploads.LineAsync(ns, ct).ConfigureAwait(false)); // first, as with the documents
        var status = await StatusAsync(ns, ct).ConfigureAwait(false);
        return new SyncBody(status.LaggingRecords, status.LaggingDocuments, status.ExpiredLeases, status.PendingPurges, status.IsInSync, queue);
    }

    private async Task<CollectionBody> BodyAsync(CollectionRow row, bool? created, CancellationToken ct) => CollectionBody.From(
        row, await instance.Core.Store.CountCollectionAsync(row.Uid, ct).ConfigureAwait(false), await instance.Core.Documents.CountsAsync(row, ct).ConfigureAwait(false), created);

    /// <summary>
    /// How far the index follows one namespace. What deleted collections left behind is the operator's to see: it has no
    /// namespace any more, and nobody finds it.
    /// </summary>
    private async Task<SyncStatus> StatusAsync(string ns, CancellationToken ct)
    {
        var sum = new SyncStatus(0, 0, 0);
        foreach (var row in await instance.Core.Store.ListCollectionsAsync(ns, ct).ConfigureAwait(false))
        {
            var one = await instance.Core.Store.SyncStatusAsync(row.Uid, ct).ConfigureAwait(false);
            sum = new SyncStatus(sum.LaggingRecords + one.LaggingRecords, sum.ExpiredLeases + one.ExpiredLeases, 0, sum.LaggingDocuments + one.LaggingDocuments);
        }

        return sum;
    }
}
