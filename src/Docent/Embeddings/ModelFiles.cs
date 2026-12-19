using System.Security.Cryptography;

namespace Docent.Embeddings;

/// <summary>Tells one local model's files from another's.</summary>
internal static class ModelFiles
{
    /// <summary>
    /// A fingerprint of a model's weights. Two models of the same shape can share every setting, so only the files
    /// themselves tell them apart.
    /// </summary>
    /// <param name="file">The model file. Weights kept beside it (<c>model.onnx_data</c>) are read too.</param>
    /// <param name="ct">Cancels the reading.</param>
    public static async Task<string> FingerprintAsync(string file, CancellationToken ct)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var model = Path.GetFileName(file);
        var parts = Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(file))!).Where(f => IsWeights(Path.GetFileName(f), model));
        foreach (var part in parts.Order(StringComparer.Ordinal))
        {
            await using var stream = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            all.AppendData(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }

        return Convert.ToHexStringLower(all.GetHashAndReset().AsSpan(0, 8));
    }

    private static bool IsWeights(string candidate, string model) =>
        candidate == model || candidate.StartsWith(model + "_data", StringComparison.Ordinal) || candidate.StartsWith(model + ".data", StringComparison.Ordinal);
}
