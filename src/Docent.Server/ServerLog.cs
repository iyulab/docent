using System.Text;
using System.Text.Json;
using Docent.Remote;

namespace Docent.Server;

/// <summary>
/// What the server writes down: which address was called, by which namespace, for which document, and what came of it.
/// Never the text of a document or a record, a question, or a key; so neither messages of the framework nor of an
/// unexpected exception, which may quote them, are written, and an unknown address is not either.
/// </summary>
internal sealed partial class ServerLog(ILogger logger)
{
    private const string NamespaceItem = "docent.namespace", NoteItem = "docent.note", FailureItem = "docent.failure";

    /// <summary>Says for the log who is asking.</summary>
    public static void By(HttpContext context, string ns) => context.Items[NamespaceItem] = ns;

    /// <summary>Adds what came of a request. It must not hold anything a user wrote.</summary>
    public static void Note(HttpContext context, string note) => context.Items[NoteItem] = note;

    public static void Failed(HttpContext context, string rule, Exception e) => context.Items[FailureItem] = (rule, e);

    /// <summary>Writes one line for each request. That somebody looked whether the server is well is not worth one.</summary>
    public async Task WriteAsync(HttpContext context, RequestDelegate next)
    {
        var started = Environment.TickCount64;
        await next(context).ConfigureAwait(false);
        var path = context.Request.Path;
        if (path.StartsWithSegments("/health")) return;

        var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var line = new StringBuilder(pattern is null or DocentServer.Unknown ? "(unknown address)" : $"{context.Request.Method} /{pattern.TrimStart('/')}");
        line.Append(' ').Append(context.RequestAborted.IsCancellationRequested ? "aborted" : context.Response.StatusCode).Append(" in ").Append(Environment.TickCount64 - started).Append(" ms");
        if (context.Items[NamespaceItem] is string ns) line.Append(" · namespace ").Append(Quote(ns));
        if (context.GetRouteValue("collection") is string collection) line.Append(" · collection ").Append(Quote(collection));
        if (pattern is not null && context.GetRouteValue("name") is not null)
        {
            // The route is «…/<part>/{**name}».
            var part = pattern[..pattern.LastIndexOf('{')];
            line.Append(" · document ").Append(Quote(context.Tail(part[part.TrimEnd('/').LastIndexOf('/')..])));
        }

        if (context.Items[NoteItem] is string note) line.Append(" · ").Append(note);
        if (context.Items[FailureItem] is not (string rule, Exception e)) Request(line.ToString());
        else if (e is not DocentException { Kind: not DocentErrorKind.Unavailable }) Failure($"{line} · {rule}{Describe(e)}");
        else Request($"{line} · {rule}");
    }

    public void FileDone(string ns, string collection, string document, string outcome, long milliseconds) =>
        Request($"file {Quote(document)} {outcome} after {milliseconds} ms · namespace {Quote(ns)} · collection {Quote(collection)}");

    public void FileFailed(string ns, string collection, string document, Exception e) =>
        Failure($"file {Quote(document)} goes back in line · namespace {Quote(ns)} · collection {Quote(collection)}{Describe(e)}");

    public void LoadFailed(string ns, string collection, string document, Exception e) =>
        Failure($"file {Quote(document)} is stored and tried again · namespace {Quote(ns)} · collection {Quote(collection)}{Describe(e)}");

    public void FolderDone(string ns, string collection, string folder, FolderRunBody run) =>
        Request($"folder {Quote(folder)} {run.State} after {(run.EndedAt - run.StartedAt)?.TotalMilliseconds:0} ms: added {run.Added ?? 0}, changed {run.Changed ?? 0}, renamed {run.Renamed ?? 0}, removed {run.Removed ?? 0}, unchanged {run.Unchanged ?? 0}, files read {run.FilesRead ?? 0} · namespace {Quote(ns)} · collection {Quote(collection)}{(run.Problem is null ? "" : $" · {run.Problem}")}");

    public void FolderFailed(string ns, string collection, string folder, Exception e) =>
        Failure($"folder {Quote(folder)} failed · namespace {Quote(ns)} · collection {Quote(collection)}{Describe(e)}");

    public void ReadinessChanged(string store, string model, string? trouble) => Readiness($"store {store} · model {model}{(trouble is null ? "" : $": {trouble}")}");

    public void RerankChanged(string? trouble) => Readiness(trouble is null ? "the reranker answers again" : $"searches go without the reranker: {trouble}");

    public void PageReadingChanged(string? trouble) => Readiness(trouble is null ? "pages are read from their pictures again" : $"a page could not be read from its picture: {trouble}");

    /// <summary>Something about the settings that is probably not meant.</summary>
    public void Doubt(string what) => Readiness(what);

    [LoggerMessage(1, LogLevel.Warning, "{Line}")]
    private partial void Readiness(string line);

    [LoggerMessage(2, LogLevel.Information, "{Line}")]
    private partial void Request(string line);

    [LoggerMessage(3, LogLevel.Error, "{Line}")]
    private partial void Failure(string line);

    /// <summary>docent's own messages say what the operator has to know. Of others only the type and the place are safe.</summary>
    private static string Describe(Exception e) => e is DocentException known ? $": {known.Message}" : $" · {e.GetType().FullName}\n{e.StackTrace}";

    private static string Quote(string text) => JsonSerializer.Serialize(text, Wire.Json);
}
