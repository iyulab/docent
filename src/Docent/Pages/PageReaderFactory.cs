using Docent.Core;

namespace Docent.Pages;

/// <summary>Implemented by the satellite package that reads pages in the process.</summary>
internal interface ILocalPageReaderLoader
{
    Task<IPageReader> LoadAsync(string folder, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Chooses what reads the pages that are pictures, as the connection string says.</summary>
internal static class PageReaderFactory
{
    internal const string LocalAssembly = "Docent.PageReading.Local";

    /// <summary>The reader; null when the connection string names none.</summary>
    public static async Task<IPageReader?> CreateAsync(ConnectionInfo connection, CancellationToken ct)
    {
        if (connection.PageReading() is not { } wanted) return null;
        if (wanted.Endpoint is null)
        {
            var loader = Satellite.Find<ILocalPageReaderLoader>(LocalAssembly)
                ?? throw connection.InvalidItem("Page Reading", $"asks for 'local', but the package {LocalAssembly} is not part of this application. Add it, or use 'openai'");
            return await loader.LoadAsync(wanted.Model, wanted.Timeout, ct).ConfigureAwait(false);
        }

        var reader = new HttpPageReader(wanted.Endpoint, wanted.Key, wanted.Model, wanted.Timeout);
        try
        {
            await reader.CheckAsync(ct).ConfigureAwait(false);
            return reader;
        }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>What the connection string says about reading pages from their pictures.</summary>
/// <param name="Endpoint">The server's address; null for a model in the process.</param>
/// <param name="Key">The server's key.</param>
/// <param name="Model">The model's name, or its folder.</param>
/// <param name="Limit">The most pages of one document.</param>
/// <param name="Timeout">The longest wait for a page.</param>
internal sealed record PageReadingItems(string? Endpoint, string? Key, string Model, int Limit, TimeSpan Timeout);
