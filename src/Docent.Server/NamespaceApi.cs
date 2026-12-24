using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>What programs do with the namespace their key belongs to.</summary>
internal sealed class NamespaceApi(LocalInstance instance, Gate gate, long maxUpload)
{
    private const string One = "/v1/collections/{collection}";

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
            await context.AnswerAsync(await StatusAsync(key.Namespace, context.RequestAborted));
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
            var documents = await instance.Core.Store.Documents.CountAsync(null, ct);
            await context.AnswerAsync(new CollectionsBody([.. rows.Select(r => CollectionBody.From(r, documents.GetValueOrDefault(r.Uid)))]));
        });
        app.MapPut(One, async (HttpContext context, string collection) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Write);
            var ct = context.RequestAborted;
            var body = context.Request.ContentLength == 0 ? new DeclareBody(null, null) : await context.JsonAsync<DeclareBody>();
            var (row, created) = await instance.EnsureAsync(key.Namespace, collection, body.Description, body.Attributes ?? [], ct);
            await context.AnswerAsync(CollectionBody.From(row, await CountsAsync(row, ct), created), created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });
        On(HttpMethods.Get, One, KeyAccess.Read, async (context, row, ct) => await context.AnswerAsync(CollectionBody.From(row, await CountsAsync(row, ct))));
        app.MapDelete(One, async (HttpContext context, string collection) =>
        {
            var key = await gate.EnterAsync(context, KeyAccess.Write);
            await instance.DeleteCollectionAsync(key.Namespace, collection, context.Request.Query["confirm"], context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        On(HttpMethods.Get, One + "/sync", KeyAccess.Read, async (context, row, ct) => await context.AnswerAsync(await instance.SyncStatusAsync(row, ct)));

        On(HttpMethods.Post, One + "/records", KeyAccess.Write, async (context, row, ct) =>
        {
            var body = await context.JsonAsync<RecordsBody>();
            var results = await instance.PutAsync(row, [.. (body.Records ?? []).Select(r => r is null ? null! : new DocentRecord(r.Id!, r.Text!)
            {
                Attributes = r.Attributes?.ToDictionary() ?? [],
                Anchor = r.Anchor is null ? null : Anchor.Parse(r.Anchor.Text),
            })], ct);
            await context.AnswerAsync(new PutResultsBody(results));
        });
        On(HttpMethods.Post, One + "/records/search", KeyAccess.Read, async (context, row, ct) =>
        {
            var found = await instance.SearchAsync(row, (await context.JsonAsync<SearchBody>()).ToRequest(), ct);
            await context.AnswerAsync(new RecordHitsBody([.. found.Hits.Select(h => StoredRecordBody.From(h.Record, h.Score))], found.Explanation));
        });
        On(HttpMethods.Get, One + "/records/{**id}", KeyAccess.Read, async (context, row, ct) =>
            await context.AnswerAsync(StoredRecordBody.From(await instance.GetAsync(row, context.Tail("/records/"), ct) ?? throw NoRecord())));
        On(HttpMethods.Delete, One + "/records/{**id}", KeyAccess.Write, async (context, row, ct) =>
        {
            if (!await instance.DeleteAsync(row, context.Tail("/records/"), ct)) throw NoRecord();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });

        On(HttpMethods.Get, One + "/documents", KeyAccess.Read, async (context, row, ct) =>
            await context.AnswerAsync(new DocumentsBody([.. (await instance.ListDocumentsAsync(row, ct)).Select(DocumentBody.From)])));
        On(HttpMethods.Post, One + "/documents/search", KeyAccess.Read, async (context, row, ct) =>
        {
            var found = await instance.SearchDocumentsAsync(row, (await context.JsonAsync<SearchBody>()).ToRequest(), ct);
            await context.AnswerAsync(new PassageHitsBody([.. found.Hits.Select(h => PassageBody.From(h.Passage, h.Score))], PassageExplanationBody.From(found.Explanation)));
        });
        On(HttpMethods.Put, One + "/documents/{**name}", KeyAccess.Write, async (context, row, ct) =>
        {
            var name = context.Tail("/documents/");
            Rules.DocumentName(name);
            if (context.Request.ContentLength > maxUpload) throw Failures.TooLarge(maxUpload);
            var (content, attributes) = await context.FileAsync();
            await context.AnswerAsync(ChangeBody.From(await instance.PutDocumentAsync(row, name, content, attributes?.ToDictionary(), ct)));
        });
        On(HttpMethods.Get, One + "/documents/{**name}", KeyAccess.Read, async (context, row, ct) =>
        {
            var document = await instance.GetDocumentAsync(row, context.Tail("/documents/"), ct) ?? throw NoDocument();
            var body = DocumentBody.From(document.Info);
            await context.AnswerAsync(context.Request.Query["include"] == "text" ? new StoredDocumentBody(body, document.Text, [.. document.Passages.Select(p => PassageBody.From(p))]) : body);
        });
        On(HttpMethods.Delete, One + "/documents/{**name}", KeyAccess.Write, async (context, row, ct) =>
        {
            if (!await instance.DeleteDocumentAsync(row, context.Tail("/documents/"), ct)) throw NoDocument();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        On(HttpMethods.Get, One + "/passages/{**id}", KeyAccess.Read, async (context, row, ct) =>
        {
            var window = await instance.ReadPassageAsync(row, PassageLocation.Parse(context.Tail("/passages/")), context.Whole("before") ?? 0, context.Whole("after") ?? 0, ct);
            await context.AnswerAsync(new WindowBody([.. window.Passages.Select(p => PassageBody.From(p))], window.Position, window.Text));
        });

        void On(string method, string pattern, KeyAccess needed, Func<HttpContext, CollectionRow, CancellationToken, Task> answer) =>
            app.MapMethods(pattern, [method], async (HttpContext context, string collection) => await answer(context, await CollectionAsync(instance, gate, context, collection, needed), context.RequestAborted));
    }

    /// <summary>The collection a request names, within the namespace of its key.</summary>
    public static async Task<CollectionRow> CollectionAsync(LocalInstance instance, Gate gate, HttpContext context, string name, KeyAccess needed)
    {
        var key = await gate.EnterAsync(context, needed).ConfigureAwait(false);
        var row = await instance.GetCollectionAsync(key.Namespace, name, context.RequestAborted).ConfigureAwait(false);
        return context.Request.Headers[Wire.CollectionHeader] is [{ Length: > 0 } generation] && generation != row.Uid ? throw Rules.MissingCollection(name) : row;
    }

    private static DocentException NoRecord() => DocentException.Missing("record_not_found", "There is no such record in this collection.", "id");

    private static DocentException NoDocument() => DocentException.Missing("document_not_found", "There is no such document in this collection.", "name");

    private async Task<DocumentCounts?> CountsAsync(CollectionRow row, CancellationToken ct) => await instance.Core.Documents.CountsAsync(row, ct).ConfigureAwait(false);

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
