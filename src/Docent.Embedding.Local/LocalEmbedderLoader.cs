using System.Text;
using Docent.Core;
using Docent.Embeddings;
using LMSupply;
using LMSupply.Embedder;
using LMSupply.Lifecycle;
using LMSupply.Text;

namespace Docent.Embedding.Local;

/// <summary>Loads a model from the disk. It never goes to the network: what is missing is named instead.</summary>
internal sealed class LocalEmbedderLoader : ILocalEmbedderLoader
{
    public async Task<IEmbedder> LoadAsync(string path, CancellationToken ct)
    {
        var file = Find(path) ?? throw DocentException.Invalid("embedding_model_not_found",
            $"The connection string item 'Model' names '{path}', but there is no model file there. Give a .onnx or .gguf file, or a folder that holds one.", "Model");
        if (file.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) && LocalModel.FindMissing(Path.GetDirectoryName(file)!) is { } missing)
        {
            throw DocentException.Invalid("embedding_model_incomplete",
                $"The connection string item 'Model' names '{path}', but the model there is not whole: '{missing}' is missing or was cut short. Copy the folder again, with all its files.", "Model");
        }

        if (file.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) && !await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Auto, ct).ConfigureAwait(false))
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "embedding_runtime_missing",
                $"The model at '{path}' needs the ONNX Runtime, which is not on this machine, and opening an instance downloads nothing. Run {nameof(LocalModel)}.{nameof(LocalModel.PrepareAsync)} once.", "Embedding");
        }

        try
        {
            var weights = await ModelFiles.FingerprintAsync(file, ct).ConfigureAwait(false);
            var model = await LocalEmbedder.LoadAsync(file, new EmbedderOptions { DisableAutoDownload = true }, null, ct).ConfigureAwait(false);

            // The library's revision covers the tokenizer, pooling and prefixes, but not the weights.
            if (model.RetrievalVectorSpaceRevision is { } settings) return new LocalModelEmbedder(model, new EmbeddingSpace("local", NameOf(file), model.Dimensions, $"{settings}-{weights}"), await MeterAsync(model, file, ct).ConfigureAwait(false));
            await model.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "embedding_model_unusable",
                $"The connection string item 'Model' names '{path}', but the model there cannot be loaded ({e.GetType().Name}).", "Model", null, e);
        }

        throw DocentException.Invalid("embedding_model_unusable", $"The connection string item 'Model' names '{path}', but the model there has no revision, so its vectors could not be told from another model's.", "Model");
    }

    /// <summary>Counts as the model does, with what it puts around a passage; a GGUF file keeps its vocabulary inside, so there a text's bytes stand in, which are never fewer than its tokens.</summary>
    private static async Task<TokenMeter?> MeterAsync(IEmbeddingModel model, string file, CancellationToken ct)
    {
        if (model.GetModelInfo() is not { MaxSequenceLength: > 0 and var limit } info) return null;
        var prefix = info.PassagePrefix ?? "";
        if (file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return new TokenMeter(limit, false, text => Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(text) + 4);
        var tokenizer = await TokenizerFactory.CreateAutoAsync(Path.GetDirectoryName(file)!, int.MaxValue, ct).ConfigureAwait(false);
        return new TokenMeter(limit, true, text => tokenizer.Encode(prefix + text, true).Length);
    }

    private static string? Find(string path)
    {
        if (File.Exists(path)) return Path.GetFullPath(path);
        if (!Directory.Exists(path)) return null;
        foreach (var candidate in new[] { "model.onnx", Path.Combine("onnx", "model.onnx") })
            if (File.Exists(Path.Combine(path, candidate)))
                return Path.GetFullPath(Path.Combine(path, candidate));

        // Several files mean several possible vector spaces, so the choice is left to the connection string.
        return Directory.GetFiles(path, "*.gguf") is [var only] ? Path.GetFullPath(only) : null;
    }

    private static string NameOf(string file)
    {
        if (file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return Path.GetFileNameWithoutExtension(file);
        var folder = new DirectoryInfo(Path.GetDirectoryName(file)!);
        if (folder is { Name: "onnx", Parent: not null }) folder = folder.Parent;

        // A download cache keeps files under models--<owner>--<name>/snapshots/<commit>.
        if (folder.Parent is { Name: "snapshots", Parent.Name: var cached }) return cached.Split("--")[^1];
        return folder.Name;
    }
}

/// <summary>A model that runs in this process.</summary>
internal sealed class LocalModelEmbedder(IEmbeddingModel model, EmbeddingSpace space, TokenMeter? tokens) : IEmbedder
{
    /// <summary>In characters: four passages of the standard length.</summary>
    private const int MostAtOnce = 4_000;

    private readonly SemaphoreSlim _turn = new(1);

    public EmbeddingSpace Space { get; } = space;

    public TokenMeter? Tokens { get; } = tokens;

    /// <summary>Texts go to the model a few at a time and from one caller at a time. More at once takes gigabytes, and is no faster: one call uses all processors.</summary>
    public async Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var vectors = new List<float[]>(texts.Count);
        while (vectors.Count < texts.Count)
        {
            var (count, length) = (0, 0);
            while (vectors.Count + count < texts.Count && (count == 0 || length + texts[vectors.Count + count].Length <= MostAtOnce)) length += texts[vectors.Count + count++].Length;
            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                vectors.AddRange(await Guard(async () => await model.EmbedPassageAsync([.. texts.Skip(vectors.Count).Take(count)], ct).ConfigureAwait(false)).ConfigureAwait(false));
            }
            finally
            {
                _turn.Release();
            }
        }

        return [.. vectors];
    }

    public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => Guard(() => model.EmbedQueryAsync(query, ct).AsTask());

    public ValueTask DisposeAsync() => model.DisposeAsync();

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw DocentException.NotAvailable("embedding_unavailable", $"The local model '{Space.Model}' failed ({e.GetType().Name}).", e, "Embedding");
        }
    }
}
