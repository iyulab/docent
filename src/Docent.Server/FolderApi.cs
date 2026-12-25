using System.Security.Cryptography;
using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>The steps of a client that brings a collection in step with a folder on its side. The client decides, by the rules all clients share; the server stores.</summary>
internal sealed class FolderApi(LocalInstance instance, Gate gate, FoldersInStep inStep, long maxUpload)
{
    private const string Base = "/v1/collections/{collection}/folder/";

    public void Map(IEndpointRouteBuilder app)
    {
        On("look", KeyAccess.Read, async (target, _, _, ct) => new FolderAnswer(
            Folder: await target.FolderAsync(ct), Readers: DocentFiles.Extensions.Append("*").ToDictionary(kind => kind, target.ReaderFor)));
        On("list", KeyAccess.Read, async (target, _, _, ct) => new FolderAnswer(Documents: await target.ListAsync(ct)));
        On("text", KeyAccess.Read, async (target, _, call, ct) => new FolderAnswer(Text: await target.ReadTextAsync(Need(call.Id, "id"), ct)));
        On("begin", KeyAccess.Write, async (target, _, call, ct) => new FolderAnswer(Run: await target.BeginRunAsync(Need(call.Folder, "folder"), ct)));
        On("finish", KeyAccess.Write, async (target, row, call, ct) =>
        {
            await target.FinishRunAsync(call.Run, ct);
            inStep.End(row.Uid);
            return new FolderAnswer(Done: true);
        });
        On("confirm", KeyAccess.Write, async (target, _, call, ct) =>
        {
            await target.ConfirmAsync(Need(call.Id, "id"), Need(call.File, "file"), ct);
            return new FolderAnswer(Done: true);
        });
        On("unread", KeyAccess.Write, async (target, _, call, ct) =>
        {
            var name = Need(call.Name, "name");
            Rules.ListedName(name);
            return new FolderAnswer(Written: await target.StoreUnreadAsync(name, Need(call.File, "file"), Need(call.Why, "why"), ct));
        });
        On("withhold", KeyAccess.Write, async (target, _, call, ct) =>
        {
            await target.WithholdAsync(Need(call.Id, "id"), Need(call.Why, "why"), ct);
            return new FolderAnswer(Done: true);
        });
        On("attributes", KeyAccess.Write, async (target, row, call, ct) =>
            new FolderAnswer(Written: await target.ChangeAttributesAsync(Need(call.Id, "id"), Rules.DocumentAttributes(row, call.Name ?? "", Need(call.Attributes, "attributes")), ct)));
        On("rename", KeyAccess.Write, async (target, _, call, ct) =>
        {
            var to = Need(call.To, "to");
            Rules.DocumentName(to);
            return new FolderAnswer(Done: await target.RenameAsync(Need(call.Id, "id"), Need(call.Name, "name"), to, Need(call.File, "file"), ct));
        });
        On("delete", KeyAccess.Write, async (target, _, call, ct) => new FolderAnswer(Done: await target.DeleteAsync(Need(call.Id, "id"), ct)));
        On("load", KeyAccess.Write, async (target, _, call, ct) =>
        {
            var (problems, embedded) = await target.LoadAsync(Need(call.Ids, "ids"), ct);
            return new FolderAnswer(Problems: problems, Embedded: embedded);
        });

        app.MapPut(Base + "readings/{**name}", async (HttpContext context, string collection) =>
        {
            var (_, target, name, content, _) = await FileAsync(context, collection, "/folder/readings/");
            var reading = await target.ReadAsync(name, "", Facts(target, name, content, 0), content, needsText: true, context.RequestAborted);
            await context.AnswerAsync(new FolderAnswer(Text: reading.Text));
        });
        app.MapPut(Base + "files/{**name}", async (HttpContext context, string collection) =>
        {
            var (row, target, name, content, attributes) = await FileAsync(context, collection, "/folder/files/");
            var modified = long.TryParse(context.Request.Query["modified"], out var ticks) && ticks > 0 ? ticks : 0;
            var normalized = attributes is null ? null : Rules.DocumentAttributes(row, name, attributes);
            var reading = await target.ReadAsync(name, "", Facts(target, name, content, modified), content, needsText: false, context.RequestAborted);
            var (written, passages, pictures) = await target.StoreAsync(reading, normalized, context.RequestAborted);
            await context.AnswerAsync(new FolderAnswer(Written: written, Passages: passages, PicturesRead: pictures));
        });

        void On(string call, KeyAccess needed, Func<IFolderTarget, CollectionRow, FolderCall, CancellationToken, Task<FolderAnswer>> answer) =>
            app.MapPost(Base + call, async (HttpContext context, string collection) =>
            {
                var row = await NamespaceApi.CollectionAsync(instance, gate, context, collection, needed);
                Turns.WorkFor(row.Namespace);
                if (needed == KeyAccess.Write) inStep.Step(row.Uid);
                var body = await context.JsonAsync<FolderCall>();
                await context.AnswerAsync(await answer(await instance.FolderTargetAsync(row, context.RequestAborted), row, body, context.RequestAborted));
            });
    }

    private async Task<(CollectionRow Row, IFolderTarget Target, string Name, byte[] Content, IReadOnlyDictionary<string, object>? Attributes)> FileAsync(HttpContext context, string collection, string after)
    {
        var row = await NamespaceApi.CollectionAsync(instance, gate, context, collection, KeyAccess.Write);
        var name = context.Tail(after);
        Rules.DocumentName(name);
        var (content, attributes) = await context.FileAsync(maxUpload);
        inStep.Step(row.Uid);
        return (row, await instance.FolderTargetAsync(row, context.RequestAborted), name, content, attributes);
    }

    private static FileFacts Facts(IFolderTarget target, string name, byte[] content, long modified) =>
        new(Convert.ToHexStringLower(SHA256.HashData(content)), content.LongLength, modified, target.ReaderFor(name).Version);

    private static T Need<T>(T? value, string name)
        where T : class => value ?? throw DocentException.Invalid("missing_field", $"The body has no '{name}'.", name);
}
