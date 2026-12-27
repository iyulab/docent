using System.Text.Json;
using LMSupply;
using LMSupply.Embedder;
using LMSupply.Lifecycle;

namespace Docent.Embedding.Local;

/// <summary>Puts a model where a connection string can name it.</summary>
public static class LocalModel
{
    private const string ListName = "docent-files.json";
    private const string SourceName = "docent-source.txt";

    /// <summary>
    /// Downloads an ONNX embedding model from Hugging Face into a folder, and the runtime it needs into this machine's
    /// cache. Nothing in docent downloads anything but the methods of this class, and only when you call them. Does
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

            // The model goes last: its presence says that the folder was complete once. The list says what belongs to it, for
            // whoever carries the folder to another machine and loses a file on the way.
            File.Copy(model, Path.Combine(folder, "model.part"), overwrite: true);
            var files = Directory.GetFiles(folder).Select(f => new FileInfo(f)).Where(f => f.Name is not (ListName or SourceName)).ToDictionary(f => f.Name == "model.part" ? "model.onnx" : f.Name, f => f.Length);
            await File.WriteAllTextAsync(Path.Combine(folder, ListName), JsonSerializer.Serialize(files), cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, SourceName), Origin(repository, model), cancellationToken).ConfigureAwait(false);
            File.Move(Path.Combine(folder, "model.part"), Path.Combine(folder, "model.onnx"));
            Directory.Delete(cache, recursive: true);
        }

        await PrepareRuntimeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads only the runtime that ONNX models need, into this machine's cache or the folder that the environment
    /// variable <c>LMSUPPLY_CACHE_DIR</c> names. For a container image whose model comes from somewhere else. Does
    /// nothing when it is already there.
    /// </summary>
    /// <param name="cancellationToken">Cancels the download.</param>
    public static async Task PrepareRuntimeAsync(CancellationToken cancellationToken = default)
    {
        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Auto, cancellationToken).ConfigureAwait(false))
            await OnnxRuntimeArtifacts.DownloadAsync(ExecutionProvider.Auto, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The first file that was there when the model was downloaded and is not now, or not whole. Null when all are, or when nobody wrote down which there were.</summary>
    internal static string? FindMissing(string folder)
    {
        var list = Path.Combine(folder, ListName);
        if (!File.Exists(list)) return null;
        Dictionary<string, long> files;
        try
        {
            files = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(list)) ?? [];
        }
        catch (JsonException)
        {
            return ListName;
        }

        foreach (var (name, length) in files)
            if (new FileInfo(Path.Combine(folder, name)) is var file && (!file.Exists || Real(file).Length != length)) return name;
        return null;

        static FileInfo Real(FileInfo file) => file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
    }

    /// <summary>Where the files are from, for whoever passes the folder on. The download keeps them under <c>snapshots/&lt;commit&gt;/</c>, as they stand in the repository.</summary>
    internal static string Origin(string repository, string model)
    {
        var steps = model.Split(Path.DirectorySeparatorChar);
        var at = Array.LastIndexOf(steps, "snapshots") + 1;
        return $"https://huggingface.co/{repository}\ncommit {steps[at]}\nmodel.onnx is {string.Join('/', steps[(at + 1)..])} there\n";
    }

    private static bool Belongs(string file, string model)
    {
        var folder = Path.GetDirectoryName(file)!;
        return file.Contains($"{Path.DirectorySeparatorChar}snapshots{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && Path.GetDirectoryName(model)!.StartsWith(folder, StringComparison.Ordinal);
    }
}
