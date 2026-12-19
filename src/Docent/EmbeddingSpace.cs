namespace Docent;

/// <summary>
/// The identity of the vectors an instance holds. Vectors of different spaces are never mixed, and docent never
/// switches providers by itself.
/// </summary>
/// <param name="Provider">The provider: <c>local</c>, <c>openai-compatible</c> or <c>deterministic</c>.</param>
/// <param name="Model">The model's name.</param>
/// <param name="Dimensions">The vectors' length.</param>
/// <param name="Revision">What else decides the vectors: for a local model, a fingerprint of its settings and one of its weights; for a server, one of the <c>Passage Prefix</c>.</param>
public sealed record EmbeddingSpace(string Provider, string Model, int Dimensions, string Revision)
{
    /// <summary>For example <c>local multilingual-e5-small · 384 dims · revision 1</c>.</summary>
    public override string ToString() => $"{Provider} {Model} · {Dimensions} dims · revision {Revision}";

    /// <summary>Whether vectors of the two can be compared. A local model is recognized by its files, not by its folder's name.</summary>
    internal bool IsSameSpaceAs(EmbeddingSpace other) =>
        Provider == other.Provider && Dimensions == other.Dimensions && Revision == other.Revision && (Provider == "local" || Model == other.Model);
}
