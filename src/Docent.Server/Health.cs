namespace Docent.Server;

/// <summary>Whether the server can do its work: whether its store answers and takes what is written, and its model answers. It says nothing about what is in it.</summary>
internal sealed class Health(KeyStore keys, SharedEmbedder model, SharedReranker? reranker, ServerLog log) : IDisposable
{
    /// <summary>How long an answer of the model, or something written, stands for the next; how long an answer of this does, or a failure; and how long either may take.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(10), Same = TimeSpan.FromSeconds(1), Patience = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _looking = new(1);
    private Answer _last = new(Answers, Answers);
    private long? _lookedAt, _wroteAt;
    private Task<string?> _writing = Task.FromResult<string?>(null);

    internal sealed record HealthBody(string Status, string? Store = null, string? Model = null);

    private const string Answers = "answers", DoesNotAnswer = "does_not_answer", CannotWrite = "cannot_write";

    private sealed record Answer(string Store, string Model)
    {
        public bool IsReady => this is { Store: Answers, Model: Answers };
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
            await context.AnswerAsync(new HealthBody(answer.IsReady ? "ready" : "not_ready", answer.Store, answer.Model), answer.IsReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    public void Dispose() => _looking.Dispose();

    private async Task<Answer> LookAsync(CancellationToken ct)
    {
        await _looking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Anybody may ask, so asking often must not cost anything.
            if (_lookedAt is { } at && Environment.TickCount64 - at < Same.TotalMilliseconds) return _last;
            var answers = await AnswersAsync(keys.ReachAsync, ct).ConfigureAwait(false);
            var trouble = answers ? await WriteAsync(ct).ConfigureAwait(false) : null;
            if (model.IsSilentFor(model.Trouble is null ? Silence : Same)) await AnswersAsync(stop => model.EmbedQueryAsync("docent", stop), ct).ConfigureAwait(false);
            var answer = new Answer(!answers ? DoesNotAnswer : trouble is null ? Answers : CannotWrite, model.Trouble is null ? Answers : DoesNotAnswer);
            if (answer != _last) log.ReadinessChanged(answer.Store, answer.Model, trouble ?? model.Trouble);
            _lookedAt = Environment.TickCount64;
            return _last = answer;
        }
        finally
        {
            _looking.Release();
        }
    }

    /// <summary>
    /// Why nothing can be written; null when it can. A store that only takes long, because somebody else writes much, is not
    /// one that cannot, and is not asked again while it is still at it.
    /// </summary>
    private async Task<string?> WriteAsync(CancellationToken ct)
    {
        if (_wroteAt is { } at && Environment.TickCount64 - at < Silence.TotalMilliseconds) return null;
        if (_writing.IsCompleted) _writing = Task.Run(async () =>
        {
            var started = Environment.TickCount64;
            try
            {
                await keys.WriteAsync(CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            catch (DocentException e)
            {
                return Environment.TickCount64 - started < Patience.TotalMilliseconds ? e.Message : null;
            }
        }, CancellationToken.None);
        try
        {
            var trouble = await _writing.WaitAsync(Patience, ct).ConfigureAwait(false);
            if (trouble is null) _wroteAt = Environment.TickCount64;
            return trouble;
        }
        catch (TimeoutException)
        {
            return null;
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
