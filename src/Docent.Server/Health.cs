namespace Docent.Server;

/// <summary>Whether the server can do its work: whether its store and its model answer. It says nothing about what is in it.</summary>
internal sealed class Health(KeyStore keys, SharedEmbedder model, SharedReranker? reranker, ServerLog log) : IDisposable
{
    /// <summary>How long an answer of the model stands for the next; how long an answer of this does, or a failure of the model; and how long either may take.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10), Same = TimeSpan.FromSeconds(1), Patience = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _looking = new(1);
    private Answer _last = new(true, true);
    private long? _lookedAt;

    internal sealed record HealthBody(string Status, string? Store = null, string? Model = null);

    private sealed record Answer(bool Store, bool Model)
    {
        public bool IsReady => Store && Model;
    }

    /// <summary>What the operator is told about the model; null while it answers.</summary>
    public string? ModelTrouble => model.Trouble;

    /// <summary>Why searches go without the reranker, when they do. It does not make the server unready: they still answer.</summary>
    public string? RerankTrouble => reranker?.Trouble;

    public void Map(IEndpointRouteBuilder app)
    {
        // For whoever restarts a server that hangs: a store or a model that is away is no reason to.
        app.MapGet("/health/live", (HttpContext context) => context.AnswerAsync(new HealthBody("live")));
        app.MapGet("/health", async (HttpContext context) =>
        {
            var answer = await LookAsync(context.RequestAborted);
            await context.AnswerAsync(new HealthBody(answer.IsReady ? "ready" : "not_ready", Word(answer.Store), Word(answer.Model)), answer.IsReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    public void Dispose() => _looking.Dispose();

    private static string Word(bool answers) => answers ? "answers" : "does_not_answer";

    private async Task<Answer> LookAsync(CancellationToken ct)
    {
        await _looking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Anybody may ask, so asking often must not cost anything.
            if (_lookedAt is { } at && Environment.TickCount64 - at < Same.TotalMilliseconds) return _last;
            var store = await AnswersAsync(keys.ReachAsync, ct).ConfigureAwait(false);
            if (model.IsSilentFor(model.Trouble is null ? Silence : Same)) await AnswersAsync(stop => model.EmbedQueryAsync("docent", stop), ct).ConfigureAwait(false);
            var answer = new Answer(store, model.Trouble is null);
            if (answer != _last) log.ReadinessChanged(Word(store), Word(answer.Model), model.Trouble);
            _lookedAt = Environment.TickCount64;
            return _last = answer;
        }
        finally
        {
            _looking.Release();
        }
    }

    private static async Task<bool> AnswersAsync(Func<CancellationToken, Task> ask, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(Patience);
        try
        {
            // A database that hangs may also hang while it is told to stop.
            await ask(stop.Token).WaitAsync(Patience, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is DocentException or TimeoutException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
