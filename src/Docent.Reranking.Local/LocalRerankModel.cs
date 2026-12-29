using LMSupply;
using LMSupply.Download;
using LMSupply.Lifecycle;

namespace Docent.Reranking.Local;

/// <summary>Puts a model that orders search results where a connection string can name it.</summary>
public static class LocalRerankModel
{
    internal const string Model = "model.onnx", Tokenizer = "tokenizer.json", Vocabulary = "vocab.txt", Pieces = "sentencepiece.bpe.model", Settings = "config.json";

    private const string SourceName = "docent-source.txt";

    // The converted repository lacks the vocabulary, which is why there are two. The commits are named so that everybody gets the same files.
    private const string Converted = "onnx-community/bge-reranker-v2-m3-ONNX", ConvertedCommit = "6f5ff65298512715a1e669753bc754d2bc8f367b", ConvertedModel = "onnx/model_int8.onnx";
    private const string Original = "BAAI/bge-reranker-v2-m3", OriginalCommit = "953dc6f6f85a1b2dbfca4c34a2796e7dde08d41e";

    /// <summary>
    /// Downloads <c>bge-reranker-v2-m3</c>, which knows many languages, in a form for processors without a graphics card
    /// into a folder (about 600 MB), and the runtime it needs into this machine's cache. Nothing in docent downloads
    /// anything but this method and those of the other packages for local models, and only when you call them. Does
    /// nothing when both are already there.
    /// </summary>
    /// <param name="folder">Where to put it. Give the same path as <c>Rerank Model</c> in the connection string. Its name is what results call the model.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    public static async Task PrepareAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        string[] others = [Tokenizer, Pieces, Settings];
        if (others.Append(Model).Any(name => !IsThere(folder, name)))
        {
            var cache = Path.Combine(folder, ".download");
            using (var hub = new HuggingFaceDownloader(cache))
            {
                var original = await hub.DownloadModelAsync(Original, others, OriginalCommit, cancellationToken: cancellationToken).ConfigureAwait(false);
                var converted = await hub.DownloadModelAsync(Converted, [ConvertedModel], ConvertedCommit, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var name in others) Take(Path.Combine(original, name), name);
                await File.WriteAllTextAsync(Path.Combine(folder, SourceName),
                    $"https://huggingface.co/{Converted}\ncommit {ConvertedCommit}\n{Model} is {ConvertedModel} there\n\nhttps://huggingface.co/{Original}\ncommit {OriginalCommit}\n{string.Join(", ", others)}\n", cancellationToken).ConfigureAwait(false);

                // The model goes last: its presence says that the folder was complete once.
                Take(Path.Combine(converted, ConvertedModel), Model);
            }

            Directory.Delete(cache, recursive: true);
        }

        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Cpu, cancellationToken).ConfigureAwait(false))
            await OnnxRuntimeArtifacts.DownloadAsync(ExecutionProvider.Cpu, null, cancellationToken).ConfigureAwait(false);

        void Take(string from, string name)
        {
            if (!File.Exists(from)) throw DocentException.NotAvailable("rerank_model_incomplete", $"'{name}' could not be downloaded. Try again.", subject: "Rerank Model");

            // A copy that is cut short does not get the name.
            var part = Path.Combine(folder, name + ".part");
            File.Copy(from, part, overwrite: true);
            File.Move(part, Path.Combine(folder, name), overwrite: true);
        }
    }

    internal static bool IsThere(string folder, string name) => new FileInfo(Path.Combine(folder, name)) is { Exists: true, Length: > 0 };
}
