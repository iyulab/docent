using LMSupply;
using LMSupply.Lifecycle;
using LMSupply.Ocr;

namespace Docent.PageReading.Local;

/// <summary>Puts a model that reads pages where a connection string can name it.</summary>
public static class LocalPageModel
{
    internal const string Detector = "det.onnx", Recognizer = "rec.onnx", Letters = "dict.txt";

    /// <summary>
    /// Downloads a model that reads a language into a folder, and the runtime it needs into this machine's cache. Nothing
    /// in docent downloads anything but this method and those of the package for local embedding, and only when you call
    /// them. Does nothing when both are already there.
    /// </summary>
    /// <param name="language">The language of the pages, for example <c>ko</c> or <c>en</c>. The Korean model reads Latin letters and digits too.</param>
    /// <param name="folder">Where to put it. Give the same path as <c>Page Reading Model</c> in the connection string. Its name is what results call the model.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    public static async Task PrepareAsync(string language, string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (FindMissing(folder) is not null)
        {
            var cache = Path.Combine(folder, ".download");
            await LocalOcr.DownloadForLanguageAsync(language, new OcrOptions { CacheDirectory = cache }, null, cancellationToken).ConfigureAwait(false);
            var files = Directory.GetFiles(cache, "*", SearchOption.AllDirectories).Where(f => f.Contains($"{Path.DirectorySeparatorChar}snapshots{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).ToArray();
            var letters = Only(files, f => f.EndsWith(".txt", StringComparison.Ordinal));
            var recognizer = Only(files, f => f.EndsWith(".onnx", StringComparison.Ordinal) && Path.GetDirectoryName(f) == Path.GetDirectoryName(letters));
            var detector = Only(files, f => f.EndsWith(".onnx", StringComparison.Ordinal) && f != recognizer);
            foreach (var (from, to) in new[] { (letters, Letters), (detector, Detector), (recognizer, Recognizer) })
            {
                // A copy that is cut short does not get the name.
                var part = Path.Combine(folder, to + ".part");
                File.Copy(from, part, overwrite: true);
                File.Move(part, Path.Combine(folder, to), overwrite: true);
            }

            Directory.Delete(cache, recursive: true);
        }

        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Auto, cancellationToken).ConfigureAwait(false))
            await OnnxRuntimeArtifacts.DownloadAsync(ExecutionProvider.Auto, null, cancellationToken).ConfigureAwait(false);

        string Only(string[] files, Func<string, bool> isMeant) => files.Where(isMeant).ToArray() is [var only]
            ? only
            : throw DocentException.Invalid("page_reading_model_unusable", $"The model for '{language}' does not have the files docent expects.", "Page Reading Model");
    }

    /// <summary>The first file that is not in the folder; null when all are.</summary>
    internal static string? FindMissing(string folder) => new[] { Detector, Recognizer, Letters }.FirstOrDefault(name => new FileInfo(Path.Combine(folder, name)) is not { Exists: true, Length: > 0 });
}
