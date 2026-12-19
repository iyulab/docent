using System.Text;
using Docent.Core;

namespace Docent.Embeddings;

/// <summary>
/// Vectors from the characters of a text, with no model: the same text always gives the same vector, and texts
/// that share character sequences are close. For tests and for trying docent out; it does not know meaning.
/// </summary>
internal sealed class DeterministicEmbedder(int dimensions) : IEmbedder
{
    public const string Name = "deterministic";
    public const int DefaultDimensions = 256;

    public EmbeddingSpace Space { get; } = new(Name, "char-ngrams", dimensions, "1");

    public Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Task.FromResult(texts.Select(text => Embed(text, dimensions)).ToArray());

    public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => Task.FromResult(Embed(query, dimensions));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static float[] Embed(string text, int dimensions)
    {
        var vector = new float[dimensions];
        var normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var runes = normalized.EnumerateRunes().Where(Rune.IsLetterOrDigit).Select(r => r.ToString()).ToArray();
        for (var size = 1; size <= 3; size++)
            for (var i = 0; i + size <= runes.Length; i++)
                vector[Bucket(string.Concat(runes.AsSpan(i, size)), dimensions)] += size;
        if (runes.Length == 0) vector[Bucket(normalized, dimensions)] = 1;
        var length = MathF.Sqrt(vector.Sum(v => v * v));
        for (var i = 0; i < vector.Length; i++) vector[i] /= length;
        return vector;
    }

    private static int Bucket(string gram, int dimensions)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(gram)) hash = (hash ^ b) * 1099511628211UL;
        return (int)(hash % (ulong)dimensions);
    }
}
