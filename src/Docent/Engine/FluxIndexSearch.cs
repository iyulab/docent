using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Docent.Core;
using Docent.Storage;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using FluxIndex.Storage.PostgreSQL;
using FluxIndex.Storage.SQLite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Docent.Engine;

/// <summary>
/// The index, kept by FluxIndex: one vector leg and one keyword leg beside the store. One item is one document with a
/// chunk for each part, and everything a search may be narrowed by is written as a presence key, which both legs match alike.
/// </summary>
internal sealed class FluxIndexSearch(SqlDialect dialect, EmbeddingSpace space) : ISearchIndex
{
    private const string Present = "1";
    private const string PartId = "record";
    private ServiceProvider? _services;
    private IVectorStore? _vectors;
    private IKeywordSearchService? _keywords;

    public Task ProvisionAsync(CancellationToken ct) => Guard(async () =>
    {
        switch (dialect)
        {
            case PostgresDialect postgres:
                await postgres.PrepareIndexAsync(ct).ConfigureAwait(false);
                break;
            case SqliteDialect sqlite:
                foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(sqlite.IndexFile + suffix);
                break;
        }

        await StartAsync(create: true, ct).ConfigureAwait(false);
        return true;
    });

    public Task OpenAsync(CancellationToken ct) => Guard(async () =>
    {
        if (dialect is SqliteDialect sqlite && !File.Exists(sqlite.IndexFile))
            throw new DocentException(DocentErrorKind.Conflict, "index_missing", $"The instance at {dialect.Location} has its records but not its index file. Restore the folder as a whole.", "Data Source");
        await StartAsync(create: false, ct).ConfigureAwait(false);
        return true;
    });

    public Task ReplaceAsync(IReadOnlyList<IndexEntry> entries, CancellationToken ct) => Guard(async () =>
    {
        var ids = entries.Select(e => DocumentId(e.Key)).ToArray();
        await _vectors!.ReplaceDocumentsAsync(ids, [.. entries.SelectMany(Chunks)], ct).ConfigureAwait(false);
        await _keywords!.ReplaceDocumentsAsync(ids, [.. entries.SelectMany(Chunks)], ct).ConfigureAwait(false);
        dialect.Forget();
        return true;
    });

    public Task DeleteAsync(ItemKey key, CancellationToken ct) => Guard(async () =>
    {
        string[] ids = [DocumentId(key)];
        await _vectors!.ReplaceDocumentsAsync(ids, [], ct).ConfigureAwait(false);
        await _keywords!.ReplaceDocumentsAsync(ids, [], ct).ConfigureAwait(false);
        dialect.Forget();
        return true;
    });

    public Task PurgeAsync(string collectionUid, CancellationToken ct) => Guard(async () =>
    {
        foreach (var kind in Enum.GetValues<ItemKind>())
        {
            var scope = new Dictionary<string, object> { [Scope(kind, collectionUid)] = Present };
            await _vectors!.DeleteByFilterAsync(scope, ct).ConfigureAwait(false);
            await _keywords!.DeleteByFilterAsync(scope, ct).ConfigureAwait(false);
        }

        dialect.Forget();
        return true;
    });

    public Task<Legs> SearchAsync(ItemKind kind, string collectionUid, string query, float[] vector, SearchConditions? conditions, IReadOnlyCollection<string>? onlyIds, int depth, CancellationToken ct) => Guard(async () =>
    {
        // Presence keys combine with «and» only, so every allowed combination is looked up by itself. A score does not
        // depend on what a search is narrowed by, so the parts can be put together by score. An item with several of the
        // wanted values is in several parts, with the same score. One after another: a search takes no more connections than before.
        var combinations = (conditions ?? SearchConditions.None).Combinations();
        if (combinations.Count == 1) return await LegsAsync(combinations[0]).ConfigureAwait(false);
        var parts = new List<Legs>();
        foreach (var combination in combinations) parts.Add(await LegsAsync(combination).ConfigureAwait(false));
        return new Legs(Best(parts.SelectMany(p => p.Vector)), Best(parts.SelectMany(p => p.Keyword)));

        // Equal scores go by ID, so that the same search gives the same order wherever the instance is.
        IReadOnlyList<Candidate> Best(IEnumerable<Candidate> candidates) => [.. candidates.DistinctBy(c => c.Id).OrderByDescending(c => c.Score).ThenBy(c => c.Id, StringComparer.Ordinal).Take(depth)];

        async Task<Legs> LegsAsync(IReadOnlyList<(string Name, string Value)> wanted)
        {
            var filter = new Dictionary<string, object> { [Scope(kind, collectionUid)] = Present };
            foreach (var (name, value) in wanted) filter[Condition(name, value)] = Present;
            if (onlyIds is not null) filter["document_id"] = onlyIds.Select(id => DocumentId(new ItemKey(kind, collectionUid, id))).ToArray();

            // Cosine similarity starts at -1, so nothing is cut off here.
            var nearest = _vectors!.SearchAsync(vector, depth, -1f, filter, ct);
            var matching = _keywords!.SearchAsync(query, new KeywordSearchOptions { MaxResults = depth, MetadataFilter = filter }, ct);
            await Task.WhenAll(nearest, matching).ConfigureAwait(false);
            return new Legs(
                Best((await nearest.ConfigureAwait(false)).Select(c => new Candidate(IdOf(c), c.Score ?? 0))),
                Best((await matching.ConfigureAwait(false)).Select(k => new Candidate(IdOf(k.Chunk), k.Score, k.Chunk.Content))));
        }
    });

    public async ValueTask DisposeAsync()
    {
        if (_services is null) return;
        foreach (var hosted in _services.GetServices<IHostedService>()) await hosted.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _services.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StartAsync(bool create, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        switch (dialect)
        {
            case PostgresDialect postgres:
                var connectionString = await postgres.IndexConnectionStringAsync(ct).ConfigureAwait(false);
                services.AddPostgreSQLVectorStore(o =>
                {
                    o.ConnectionString = connectionString;
                    o.EmbeddingDimensions = space.Dimensions;
                    o.AutoMigrate = create;
                });
                services.AddPostgreSQLKeywordSearch(connectionString, create);
                break;
            case SqliteDialect sqlite:
                services.AddSQLiteVecVectorStore(o =>
                {
                    o.DatabasePath = sqlite.IndexFile;
                    o.VectorDimension = space.Dimensions;
                    o.FallbackToInMemoryOnError = false;
                    o.UseFts5 = false;
                });
                services.AddSQLiteKeywordSearch($"Data Source={sqlite.IndexFile}");
                break;
        }

        _services = services.BuildServiceProvider();
        foreach (var hosted in _services.GetServices<IHostedService>()) await hosted.StartAsync(ct).ConfigureAwait(false);
        if (create)
            foreach (var initializer in _services.GetServices<IStorageInitializer>()) initializer.InitializeSync(_services);
        _vectors = _services.GetRequiredService<IVectorStore>();
        _keywords = _services.GetRequiredService<IKeywordSearchService>();
        _vectors.BindIdentity(new EmbeddingIdentity { Provider = space.Provider, Model = space.Model, Dimension = space.Dimensions, Revision = space.Revision });
    }

    private static IEnumerable<DocumentChunk> Chunks(IndexEntry entry)
    {
        var document = DocumentId(entry.Key);
        for (var i = 0; i < entry.Parts.Count; i++)
        {
            var (part, vector) = entry.Parts[i];
            var chunk = DocumentChunk.Create(document, part.Text, i, entry.Parts.Count);
            chunk.Id = i == 0 ? document : Fingerprint(document, i.ToString(CultureInfo.InvariantCulture));
            chunk.Metadata = new Dictionary<string, object> { [PartId] = part.Id, [Scope(entry.Key.Kind, entry.Key.CollectionUid)] = Present };
            foreach (var (name, values) in entry.Attributes)
                foreach (var value in values)
                    chunk.Metadata[Condition(name, value)] = Present;
            chunk.SetEmbedding(vector);
            yield return chunk;
        }
    }

    private static string IdOf(DocumentChunk chunk) => Convert.ToString(chunk.Metadata![PartId], CultureInfo.InvariantCulture)!;

    private static string DocumentId(ItemKey key) => Fingerprint(key.Kind == ItemKind.Record ? key.CollectionUid : Scope(key.Kind, key.CollectionUid), key.Id);

    private static string Scope(ItemKind kind, string collectionUid) => (kind == ItemKind.Record ? "c_" : "d_") + collectionUid;

    private static string Condition(string name, string value) => "a_" + Fingerprint(name, value);

    private static string Fingerprint(string first, string second) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{first.Length}:{first}{second}")).AsSpan(0, 16));

    private async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not DocentException and not OperationCanceledException)
        {
            throw Refusal(e, dialect.Location);
        }
    }

    /// <summary>What the caller is told when the engine fails.</summary>
    internal static DocentException Refusal(Exception e, string location)
    {
        var cause = e.GetBaseException();

        // Not a fault that passes: the program was put together from packages that do not fit each other.
        if (cause is TypeLoadException or MissingMemberException)
        {
            return DocentException.Conflicting("packages_mismatch",
                $"The search index cannot run with the packages this program was built with ({cause.GetType().Name}: {cause.Message}).\nThe usual cause is Entity Framework Core in two versions. Reference every Entity Framework Core package of the program, also Microsoft.EntityFrameworkCore.Sqlite, in the same version.", inner: e);
        }

        var failure = e as DbException ?? cause as DbException;
        if (failure is not null && SqlStore.IsFull(failure))
            return DocentException.NotAvailable("index_unavailable", $"The search index of the instance at {location} has no room left on its disk (code {SqlStore.Code(failure)}). The records themselves are safe.", e);
        var code = failure?.SqlState;
        return DocentException.NotAvailable("index_unavailable", $"The search index of the instance at {location} failed ({cause.GetType().Name}{(code is null ? "" : $", code {code}")}). The records themselves are safe.", e);
    }
}
