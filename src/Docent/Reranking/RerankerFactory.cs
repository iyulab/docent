using Docent.Core;

namespace Docent.Reranking;

/// <summary>Implemented by the satellite package that orders results in the process.</summary>
internal interface ILocalRerankerLoader
{
    Task<IReranker> LoadAsync(string path, int depth, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Chooses the reranker, as the connection string says.</summary>
internal static class RerankerFactory
{
    internal const string LocalAssembly = "Docent.Reranking.Local";

    /// <summary>The reranker; null when the connection string names none.</summary>
    public static async Task<IReranker?> CreateAsync(ConnectionInfo connection, CancellationToken ct)
    {
        if (connection.Rerank() is not { } wanted) return null;
        if (wanted.Endpoint is not null) return new HttpReranker(wanted.Endpoint, wanted.Key, wanted.Model, wanted.Depth, wanted.Timeout);
        var loader = Satellite.Find<ILocalRerankerLoader>(LocalAssembly)
            ?? throw connection.InvalidItem("Rerank", $"asks for 'local', but the package {LocalAssembly} is not part of this application. Add it, or name a server with 'Rerank Endpoint'");
        return await loader.LoadAsync(wanted.Model, wanted.Depth, wanted.Timeout, ct).ConfigureAwait(false);
    }
}

/// <summary>What the connection string says about the reranker.</summary>
/// <param name="Endpoint">The server's address; null for a model in the process.</param>
/// <param name="Key">The server's key.</param>
/// <param name="Model">The model's name, or its folder.</param>
/// <param name="Depth">How many of the first results are judged.</param>
/// <param name="Timeout">The longest wait for the scores.</param>
internal sealed record RerankItems(string? Endpoint, string? Key, string Model, int Depth, TimeSpan Timeout)
{
    public const int StandardDepth = 20;
    public static readonly TimeSpan StandardTimeout = TimeSpan.FromSeconds(10);
}
