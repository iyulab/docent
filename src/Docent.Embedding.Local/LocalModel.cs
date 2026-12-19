using LMSupply;
using LMSupply.Embedder;
using LMSupply.Lifecycle;

namespace Docent.Embedding.Local;

/// <summary>Puts a model where a connection string can name it.</summary>
public static class LocalModel
{
    /// <summary>
    /// Downloads an ONNX embedding model from Hugging Face into a folder, and the runtime it needs into this machine's
    /// cache. This is the only part of docent that downloads anything, and it does so only when you call it. Does
    /// nothing when both are already there.
    /// </summary>
    /// <param name="repository">The model's repository, for example <c>intfloat/multilingual-e5-small</c>.</param>
    /// <param name="folder">Where to put it. Give the same path as <c>Model</c> in the connection string.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    public static async Task PrepareAsync(string repository, string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!File.Exists(Path.Combine(folder, "model.onnx")))
        {
            var cache = Path.Combine(folder, ".download");
            await LocalEmbedder.DownloadModelAsync(repository, new EmbedderOptions { CacheDirectory = cache }, null, cancellationToken).ConfigureAwait(false);
            var model = Directory.GetFiles(cache, "*.onnx", SearchOption.AllDirectories) is [var only]
                ? only
                : throw DocentException.Invalid("embedding_model_unusable", $"The repository '{repository}' does not hold exactly one ONNX model that fits this machine.", "Model");
            foreach (var file in Directory.GetFiles(cache, "*", SearchOption.AllDirectories).Where(f => f != model && Belongs(f, model)))
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);

            // The model goes last: its presence says that the folder is complete.
            File.Copy(model, Path.Combine(folder, "model.part"), overwrite: true);
            File.Move(Path.Combine(folder, "model.part"), Path.Combine(folder, "model.onnx"));
            Directory.Delete(cache, recursive: true);
        }

        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Auto, cancellationToken).ConfigureAwait(false))
            await OnnxRuntimeArtifacts.DownloadAsync(ExecutionProvider.Auto, null, cancellationToken).ConfigureAwait(false);
    }

    private static bool Belongs(string file, string model)
    {
        var folder = Path.GetDirectoryName(file)!;
        return file.Contains($"{Path.DirectorySeparatorChar}snapshots{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && Path.GetDirectoryName(model)!.StartsWith(folder, StringComparison.Ordinal);
    }
}
