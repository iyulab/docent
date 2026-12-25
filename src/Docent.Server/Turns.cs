using Docent.Core;

namespace Docent.Server;

/// <summary>
/// Shares the calls to the model. There are never more at once than the setting allows. Questions go first, for somebody
/// waits for the answer; what is being indexed takes turns by namespace, so that much of one does not hold up the others.
/// </summary>
internal sealed class Turns(int most)
{
    private static readonly AsyncLocal<string?> Asking = new();
    private readonly Lock _lock = new();
    private readonly Queue<TaskCompletionSource> _questions = [];
    private readonly LinkedList<(string Namespace, Queue<TaskCompletionSource> Waiting)> _indexing = [];
    private int _running;

    /// <summary>Says for which namespace this flow of execution works.</summary>
    public static void WorkFor(string ns) => Asking.Value = ns;

    public async Task<T> TakeAsync<T>(bool isQuestion, Func<Task<T>> call, CancellationToken ct)
    {
        await WaitAsync(isQuestion, ct).ConfigureAwait(false);
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            Next();
        }
    }

    private async Task WaitAsync(bool isQuestion, CancellationToken ct)
    {
        TaskCompletionSource mine;
        lock (_lock)
        {
            if (_running < most)
            {
                _running++;
                return;
            }

            mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (isQuestion) _questions.Enqueue(mine);
            else Of(Asking.Value ?? "").Enqueue(mine);
        }

        // Whoever gives up is passed over when the turn comes.
        await using (ct.Register(() => mine.TrySetCanceled(ct)).ConfigureAwait(false)) await mine.Task.ConfigureAwait(false);
    }

    private Queue<TaskCompletionSource> Of(string ns)
    {
        foreach (var (name, waiting) in _indexing)
            if (name == ns) return waiting;
        return _indexing.AddLast((ns, new Queue<TaskCompletionSource>())).Value.Waiting;
    }

    private void Next()
    {
        lock (_lock)
        {
            while (_questions.TryDequeue(out var question))
                if (question.TrySetResult()) return;
            while (_indexing.First is { } first)
            {
                // The namespace goes to the end of the line whether or not its turn is taken.
                _indexing.RemoveFirst();
                var given = false;
                while (!given && first.Value.Waiting.TryDequeue(out var next)) given = next.TrySetResult();
                if (first.Value.Waiting.Count > 0) _indexing.AddLast(first);
                if (given) return;
            }

            _running--;
        }
    }
}

/// <summary>The reranker behind turns of its own, for it is another model. Whoever is asked, somebody waits for the answer.</summary>
internal sealed class SharedReranker(IReranker inner, Turns turns) : IReranker
{
    /// <summary>Why the last call failed; null when it did not.</summary>
    public string? Trouble { get; private set; }

    /// <summary>Hears when the reranker begins to fail and, with null, when it works again.</summary>
    public Action<string?>? Changed { get; set; }

    public string Model => inner.Model;

    public int Depth => inner.Depth;

    public async Task<RerankScores> ScoreAsync(string query, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var scores = await turns.TakeAsync(true, () => inner.ScoreAsync(query, texts, ct), ct).ConfigureAwait(false);
        var (before, now) = (Trouble, scores.Problem);
        Trouble = now;

        // The words count the seconds until the next try, so only the change between working and not is told.
        if (before is null != now is null) Changed?.Invoke(now);
        return scores;
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>What reads pages behind turns of its own, by namespace: the long scan of one does not hold up the single page of another.</summary>
internal sealed class SharedPageReader(IPageReader inner) : IPageReader
{
    private readonly Turns _turns = new(inner.Parallel);

    /// <summary>Hears when pages begin to fail and, with null, when one is read again.</summary>
    public Action<string?>? Changed { get; set; }

    private string? _trouble;

    public string Model => inner.Model;

    public string Version => inner.Version;

    public int Parallel => inner.Parallel;

    public async Task<PageAnswer> ReadAsync(byte[] png, CancellationToken ct)
    {
        var answer = await _turns.TakeAsync(false, () => inner.ReadAsync(png, ct), ct).ConfigureAwait(false);
        var before = Interlocked.Exchange(ref _trouble, answer.Problem);
        if (before is null != answer.Problem is null) Changed?.Invoke(answer.Problem);
        return answer;
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>The instance's model behind the shared turns. It remembers how the last call went.</summary>
internal sealed class SharedEmbedder(IEmbedder inner, Turns turns) : IEmbedder
{
    private long _lastAnswer = Environment.TickCount64;
    private int _running;

    /// <summary>Why the last call failed; null when it did not.</summary>
    public string? Trouble { get; private set; }

    public EmbeddingSpace Space => inner.Space;

    public TokenMeter? Tokens => inner.Tokens;

    /// <summary>Whether nothing was asked of the model for so long, so that how the last call went says little.</summary>
    public bool IsSilentFor(TimeSpan time) => Volatile.Read(ref _running) == 0 && Environment.TickCount64 - Interlocked.Read(ref _lastAnswer) > time.TotalMilliseconds;

    public Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct) => AskAsync(false, () => inner.EmbedRecordsAsync(texts, ct), ct);

    public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => AskAsync(true, () => inner.EmbedQueryAsync(query, ct), ct);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private async Task<T> AskAsync<T>(bool isQuestion, Func<Task<T>> call, CancellationToken ct)
    {
        Interlocked.Increment(ref _running);
        try
        {
            var result = await turns.TakeAsync(isQuestion, call, ct).ConfigureAwait(false);
            Note(null);
            return result;
        }
        catch (DocentException e)
        {
            // A model that refuses one text is there for the others.
            Note(e.Rule == IndexLoader.EmbeddingRefused ? null : e.Message);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private void Note(string? trouble)
    {
        Trouble = trouble;
        Interlocked.Exchange(ref _lastAnswer, Environment.TickCount64);
    }
}
