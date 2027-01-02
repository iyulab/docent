using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>What the operator does: keys and whole namespaces. Nothing here shows what a namespace holds.</summary>
internal sealed class OperatorApi(LocalInstance instance, Gate gate, KeyStore keys, Intake intake, UploadStore uploads, Health health)
{
    internal sealed record IssueBody(string? Namespace, KeyAccess? Access, string? Label);

    internal sealed record KeyBody(string Id, string Namespace, KeyAccess Access, string? Label, DateTimeOffset CreatedAt, string? Key = null)
    {
        public static KeyBody From(KeyRow row, string? key = null) => new(row.Id, row.Namespace, row.Access, row.Label, row.CreatedAt, key);
    }

    internal sealed record KeysBody(IReadOnlyList<KeyBody> Keys);

    internal sealed record NamespaceBody(string Namespace, int Collections, long Records, long Documents, long Passages);

    internal sealed record NamespacesBody(IReadOnlyList<NamespaceBody> Namespaces);

    internal sealed record StatusBody(
        string Version, long LaggingRecords, long LaggingDocuments, long ExpiredLeases, long PendingPurges, bool IsInSync, QueueBody Queue, long FilesReadSinceStart, string? ModelTrouble, string? RerankTrouble);

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/keys", async (HttpContext context) =>
        {
            await gate.EnterOperatorAsync(context);
            var body = await context.JsonAsync<IssueBody>();
            Rules.Namespace(body.Namespace!);
            if (body.Label is { } label && (label.Length > DocentLimits.MaxNameLength || label.Any(char.IsControl)))
                throw DocentException.Invalid("invalid_label", $"A label has at most {DocentLimits.MaxNameLength} characters and no control characters.", "label");
            var access = body.Access ?? throw DocentException.Invalid("missing_field", "Say what the key may do: 'access' is 'read' or 'write'.", "access");
            var (row, key) = await keys.IssueAsync(body.Namespace!, access, body.Label, context.RequestAborted);
            await context.AnswerAsync(KeyBody.From(row, key), StatusCodes.Status201Created);
        });
        app.MapGet("/v1/keys", async (HttpContext context) =>
        {
            await gate.EnterOperatorAsync(context);
            var ns = context.Request.Query["namespace"] is [{ Length: > 0 } one] ? one : null;
            await context.AnswerAsync(new KeysBody([.. (await keys.ListAsync(ns, context.RequestAborted)).Select(k => KeyBody.From(k))]));
        });
        app.MapDelete("/v1/keys/{id}", async (HttpContext context, string id) =>
        {
            await gate.EnterOperatorAsync(context);
            if (!await keys.RevokeAsync(id, context.RequestAborted)) throw DocentException.Missing("key_not_found", "There is no key with this ID.", "id");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        app.MapGet("/v1/namespaces", async (HttpContext context) =>
        {
            await gate.EnterOperatorAsync(context);
            await context.AnswerAsync(new NamespacesBody(await NamespacesAsync(null, context.RequestAborted)));
        });
        app.MapDelete("/v1/namespaces", async (HttpContext context) =>
        {
            await gate.EnterOperatorAsync(context);
            var ct = context.RequestAborted;
            string? ns = context.Request.Query["namespace"];
            Rules.Namespace(ns!);
            if (context.Request.Query["confirm"] != ns)
                throw DocentException.Invalid("confirmation_required", "Deleting a namespace removes all its collections with everything in them, and its keys. Pass its name again as 'confirm' to go ahead.", "confirm");

            // Keys first, so that nobody fills the namespace while it is being emptied.
            foreach (var key in await keys.ListAsync(ns, ct)) await keys.RevokeAsync(key.Id, ct);
            foreach (var row in await instance.Core.Store.ListCollectionsAsync(ns, ct)) await intake.DeleteCollectionAsync(row, row.Name, ct);
            await context.AnswerAsync((await NamespacesAsync(ns, ct)).SingleOrDefault() ?? new NamespaceBody(ns!, 0, 0, 0, 0));
        });
        app.MapGet("/v1/status", async (HttpContext context) =>
        {
            await gate.EnterOperatorAsync(context);
            var ct = context.RequestAborted;
            var queue = NamespaceApi.Queue(await uploads.LineAsync(null, ct)); // first, so that an empty one means that what it held is in the status
            var status = await instance.SyncStatusAsync(null, ct);
            await context.AnswerAsync(new StatusBody(DocentServer.Version, status.LaggingRecords, status.LaggingDocuments, status.ExpiredLeases, status.PendingPurges, status.IsInSync,
                queue, intake.FilesRead, health.ModelTrouble, health.RerankTrouble));
        });
    }

    private async Task<IReadOnlyList<NamespaceBody>> NamespacesAsync(string? ns, CancellationToken ct)
    {
        var records = await instance.Core.Store.CountCollectionsAsync(ns, ct).ConfigureAwait(false);
        var documents = await instance.Core.Store.Documents.CountAsync(null, ct).ConfigureAwait(false);
        return [.. (await instance.Core.Store.ListCollectionsAsync(ns, ct).ConfigureAwait(false)).GroupBy(c => c.Namespace).Select(group => new NamespaceBody(
            group.Key, group.Count(), group.Sum(c => records.GetValueOrDefault(c.Uid).Records), group.Sum(c => documents.GetValueOrDefault(c.Uid)?.Documents ?? 0), group.Sum(c => documents.GetValueOrDefault(c.Uid)?.Passages ?? 0)))];
    }
}
