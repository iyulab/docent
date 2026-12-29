using System.Globalization;
using System.Text.Json;
using Docent.Core;
using LMSupply;
using LMSupply.Lifecycle;
using LMSupply.Reranker;

namespace Docent.Reranking.Local;

/// <summary>Loads a model from the disk. It never goes to the network: what is missing is named instead.</summary>
internal sealed class LocalRerankerLoader : ILocalRerankerLoader
{
    /// <summary>In tokens. What a model takes when its folder does not say.</summary>
    private const int Usual = 512;

    /// <summary>In tokens. About what the longest text has that is judged.</summary>
    private const int Most = 2048;

    /// <summary>A search does not take a large machine for itself. With a number given, the threads also sleep between searches instead of spinning.</summary>
    private const int MostThreads = 8;

    public async Task<IReranker> LoadAsync(string path, int depth, TimeSpan timeout, CancellationToken ct)
    {
        var file = Path.GetFullPath(path.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) ? path : Path.Combine(path, LocalRerankModel.Model));
        if (!File.Exists(file))
            throw DocentException.Invalid("rerank_model_not_found", $"The connection string item 'Rerank Model' names '{path}', but there is no model there. Give a folder that holds {LocalRerankModel.Model}, or a .onnx file.", "Rerank Model");
        var folder = Path.GetDirectoryName(file)!;
        if (!LocalRerankModel.IsThere(folder, LocalRerankModel.Tokenizer) && !LocalRerankModel.IsThere(folder, LocalRerankModel.Vocabulary))
            throw DocentException.Invalid("rerank_model_incomplete", $"{LocalRerankModel.Tokenizer} is not beside the model that the connection string item 'Rerank Model' names. Copy the folder again, with all its files.", "Rerank Model");
        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Cpu, ct).ConfigureAwait(false))
        {
            throw DocentException.Invalid("rerank_runtime_missing",
                $"The model that 'Rerank Model' names needs the ONNX Runtime, which is not on this machine, and opening an instance downloads nothing. Run {nameof(LocalRerankModel)}.{nameof(LocalRerankModel.PrepareAsync)} once.", "Rerank");
        }

        IRerankerModel? model = null;
        try
        {
            // A few texts at a time: more at once takes gigabytes, and is slower.
            model = await global::LMSupply.Reranker.LocalReranker.LoadAsync(file, new RerankerOptions { DisableAutoDownload = true, Provider = ExecutionProvider.Cpu, MaxSequenceLength = LongestOf(folder), BatchSize = LocalReranker.AtOnce, ThreadCount = Math.Min(Environment.ProcessorCount, MostThreads) }, null, ct).ConfigureAwait(false);
            await model.WarmupAsync(ct).ConfigureAwait(false);
            return new LocalReranker(model, new DirectoryInfo(folder).Name, depth, timeout);
        }
        catch (Exception e)
        {
            if (model is not null) await model.DisposeAsync().ConfigureAwait(false);
            if (e is OperationCanceledException) throw;
            throw new DocentException(DocentErrorKind.InvalidInput, "rerank_model_unusable",
                $"The connection string item 'Rerank Model' names '{path}', but the model there cannot be loaded ({e.GetType().Name}). It has to be a reranker, with the files of its tokenizer beside it.", "Rerank Model", null, e);
        }
    }

    /// <summary>How many tokens the model has places for. More would make it fail.</summary>
    internal static int LongestOf(string folder)
    {
        var file = Path.Combine(folder, LocalRerankModel.Settings);
        if (!File.Exists(file)) return Usual;
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(file));

            // Some families count two places that no token gets.
            return settings.RootElement.TryGetProperty("max_position_embeddings", out var places) && places.TryGetInt32(out var count) && count > 2 ? Math.Min(count - 2, Most) : Usual;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return Usual;
        }
    }
}

/// <summary>A model that runs in this process, on the processor. A search does not depend on it, so a failure is an answer.</summary>
internal sealed class LocalReranker(IRerankerModel model, string name, int depth, TimeSpan timeout) : IReranker
{
    public const int AtOnce = 4;

    /// <summary>One call uses all the threads there are for it, so they take turns.</summary>
    private readonly SemaphoreSlim _turn = new(1);
    private readonly Rest _rest = new();

    public string Model => name;

    public int Depth => depth;

    public async Task<RerankScores> ScoreAsync(string query, IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (_rest.Left is { } left) return new RerankScores(null, left);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(ct);
        late.CancelAfter(timeout);
        var (waited, hasTurn) = (false, false);
        try
        {
            if (!(hasTurn = _turn.Wait(0, CancellationToken.None)))
            {
                waited = true;
                await _turn.WaitAsync(late.Token).ConfigureAwait(false);
                hasTurn = true;
            }

            // Texts of like length go together, for the short ones are filled up to the longest.
            var order = Enumerable.Range(0, texts.Count).OrderBy(i => texts[i].Length).ToArray();
            var judged = await Task.Run(() => model.ScoreAsync(query, order.Select(i => texts[i]), late.Token), late.Token).ConfigureAwait(false);
            if (judged.Length != texts.Count || !judged.All(float.IsFinite)) return new RerankScores(null, "the model did not give a score for each text");
            var scores = new double[texts.Count];
            for (var i = 0; i < order.Length; i++) scores[order[i]] = judged[i];
            return new RerankScores(scores, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (waited) return new RerankScores(null, string.Create(CultureInfo.InvariantCulture, $"the model was busy with other searches and did not answer within {timeout.TotalSeconds:0.#} s"));
            _rest.Begin();
            return new RerankScores(null, string.Create(CultureInfo.InvariantCulture, $"the model did not answer within {timeout.TotalSeconds:0.#} s"));
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            return new RerankScores(null, $"the model failed ({e.GetType().Name})");
        }
        finally
        {
            if (hasTurn) _turn.Release();
        }
    }

    public ValueTask DisposeAsync() => model.DisposeAsync();
}
