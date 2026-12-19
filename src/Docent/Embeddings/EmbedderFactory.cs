using System.Reflection;
using Docent.Core;

namespace Docent.Embeddings;

/// <summary>Implemented by the satellite package that runs models in the process.</summary>
internal interface ILocalEmbedderLoader
{
    Task<IEmbedder> LoadAsync(string path, CancellationToken ct);
}

/// <summary>Chooses the embedder the connection string names.</summary>
internal static class EmbedderFactory
{
    internal const string LocalAssembly = "Docent.Embedding.Local";

    public static async Task<IEmbedder> CreateAsync(ConnectionInfo connection, EmbeddingSpace? recorded, string location, CancellationToken ct)
    {
        switch (connection.Provider)
        {
            case null:
                throw connection.MissingEmbedding(recorded);
            case "deterministic":
                return new DeterministicEmbedder(connection.DimensionsValue
                    ?? (recorded?.Provider == DeterministicEmbedder.Name ? recorded.Dimensions : DeterministicEmbedder.DefaultDimensions));
            case "openai":
                var endpoint = connection.EmbeddingEndpointValue ?? throw connection.MissingItem("Embedding Endpoint", "'Embedding=openai' needs the server's base address, for example http://localhost:8080/v1");
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    throw connection.InvalidItem("Embedding Endpoint", "must be an http or https address");
                var model = connection.ModelValue ?? throw connection.MissingItem("Model", "'Embedding=openai' needs the model's name as the server knows it");
                if (connection.DimensionsValue is null && recorded is not null && recorded.Provider != OpenAiCompatibleEmbedder.Name)
                    throw SpaceMismatch(location, recorded, $"{OpenAiCompatibleEmbedder.Name} {model}");
                var dimensions = connection.DimensionsValue ?? recorded?.Dimensions
                    ?? throw connection.MissingItem("Dimensions", "A new instance with 'Embedding=openai' needs the length of the model's vectors");
                return new OpenAiCompatibleEmbedder(endpoint, connection.EmbeddingKeyValue, model, dimensions, connection.QueryPrefixValue, connection.PassagePrefixValue);
            default:
                var path = connection.ModelValue ?? throw connection.MissingItem("Model", "'Embedding=local' needs the path of the model file or its folder");
                return await Loader(connection).LoadAsync(path, ct).ConfigureAwait(false);
        }
    }

    public static DocentException SpaceMismatch(string location, EmbeddingSpace recorded, string asked) => DocentException.Conflicting(
        "embedding_space_mismatch",
        $"The instance at {location} was built with '{recorded}',\nbut the connection string asks for '{asked}'.\nOpen it with the instance's model, or create a new instance for the other model.",
        "Embedding");

    private static ILocalEmbedderLoader Loader(ConnectionInfo connection)
    {
        Assembly assembly;
        try
        {
            assembly = Assembly.Load(LocalAssembly);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            throw connection.InvalidItem("Embedding", $"asks for 'local', but the package {LocalAssembly} is not part of this application. Add it, or use 'openai'");
        }

        var type = assembly.GetTypes().Single(t => t.IsClass && typeof(ILocalEmbedderLoader).IsAssignableFrom(t));
        return (ILocalEmbedderLoader)Activator.CreateInstance(type, nonPublic: true)!;
    }
}
