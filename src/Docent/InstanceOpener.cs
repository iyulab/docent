using Docent.Core;
using Docent.Embeddings;
using Docent.Engine;
using Docent.Pages;
using Docent.Reranking;
using Docent.Storage;

namespace Docent;

/// <summary>Opens or creates the instance a connection names. This is the one place that picks implementations.</summary>
internal static class InstanceOpener
{
    public static SqlDialect DialectFor(ConnectionInfo connection) =>
        connection.IsPostgres ? new PostgresDialect(connection.DriverItems, connection.SchemaName) : new SqliteDialect(connection.Folder!);

    public static Task<RecordCore> OpenAsync(ConnectionInfo connection, CancellationToken ct) =>
        OpenAsync(connection, (recorded, location) => EmbedderFactory.CreateAsync(connection, recorded, location, ct), ct);

    /// <param name="connection">What the caller asked for.</param>
    /// <param name="embedderFor">Gives the embedder, from the space the instance recorded (null when it is new) and the instance's location.</param>
    /// <param name="ct">Cancels the opening.</param>
    /// <param name="share">Stands in front of the reranker, where many share it.</param>
    /// <param name="sharePages">Stands in front of what reads pages, where many share it.</param>
    internal static async Task<RecordCore> OpenAsync(ConnectionInfo connection, Func<EmbeddingSpace?, string, Task<IEmbedder>> embedderFor, CancellationToken ct, Func<IReranker, IReranker>? share = null, Func<IPageReader, IPageReader>? sharePages = null)
    {
        // Asked first: what is wrong with these items is said before any model is loaded.
        var items = connection.PageReading();
        var reranker = await RerankerAsync(connection, share, ct).ConfigureAwait(false);
        PictureReading? pages = null;
        var dialect = DialectFor(connection);
        var store = new SqlRecordStore(dialect);
        IEmbedder? embedder = null;
        ISearchIndex? index = null;
        try
        {
            if (await PageReaderFactory.CreateAsync(connection, ct).ConfigureAwait(false) is { } reader) pages = new PictureReading(sharePages is null ? reader : sharePages(reader), store.Documents.Pages, items!.Limit);
            var facts = await store.ReadFactsAsync(ct).ConfigureAwait(false);

            // Before anything is created, so that a wrong connection string leaves nothing behind.
            var recorded = facts is { State: InstanceFacts.Ready } ? facts.Space : null;
            embedder = await embedderFor(recorded, store.Location).ConfigureAwait(false);
            if (recorded is null)
            {
                await using (await store.LockCreationAsync(ct).ConfigureAwait(false))
                {
                    facts = await store.ReadFactsAsync(ct).ConfigureAwait(false);
                    if (facts is not { State: InstanceFacts.Ready })
                    {
                        facts = new InstanceFacts(InstanceFacts.CurrentFormat, InstanceFacts.Creating, embedder.Space, connection.LimitsForCreation());
                        await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                        index = new FluxIndexSearch(dialect, facts.Space);
                        await index.ProvisionAsync(ct).ConfigureAwait(false);
                        if (dialect is SqliteDialect fresh) await fresh.MarkErasedAsync(ct).ConfigureAwait(false);
                        facts = facts with { State = InstanceFacts.Ready };
                        await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                        return new RecordCore(store, index, embedder, facts, reranker, pages: pages);
                    }
                }
            }

            if (!facts!.Space.IsSameSpaceAs(embedder.Space)) throw EmbedderFactory.SpaceMismatch(store.Location, facts.Space, embedder.Space.ToString());
            connection.CheckLimits(facts.Limits);
            if (facts.Format < InstanceFacts.CurrentFormat)
            {
                // Earlier formats lack tables and columns, not content: they are added, and the records stay as they are.
                await using (await store.LockCreationAsync(ct).ConfigureAwait(false))
                {
                    facts = facts with { Format = InstanceFacts.CurrentFormat };
                    await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                }
            }

            if (dialect is SqliteDialect files) await files.EraseOnceAsync(ct).ConfigureAwait(false);

            // The index keeps its vectors under the space's recorded name. The embedder may name the same space otherwise:
            // a local model is called after its folder, and a folder can be renamed.
            index = new FluxIndexSearch(dialect, facts.Space);
            await index.OpenAsync(ct).ConfigureAwait(false);
            return new RecordCore(store, index, embedder, facts, reranker, pages: pages);
        }
        catch
        {
            if (index is not null) await index.DisposeAsync().ConfigureAwait(false);
            if (embedder is not null) await embedder.DisposeAsync().ConfigureAwait(false);
            await store.DisposeAsync().ConfigureAwait(false);
            if (reranker is not null) await reranker.DisposeAsync().ConfigureAwait(false);
            if (pages is not null) await pages.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The reranker, checked. One that does not answer is no reason not to open: each search says so until it does.</summary>
    private static async Task<IReranker?> RerankerAsync(ConnectionInfo connection, Func<IReranker, IReranker>? share, CancellationToken ct)
    {
        if (await RerankerFactory.CreateAsync(connection, ct).ConfigureAwait(false) is not { } named) return null;
        var reranker = new CheckedReranker(named);
        if (await reranker.CheckAsync(ct).ConfigureAwait(false) != false) return share is null ? reranker : share(reranker);
        await reranker.DisposeAsync().ConfigureAwait(false);
        throw DocentException.Conflicting("rerank_cannot_tell",
            $"The reranker '{reranker.Model}' {CheckedReranker.CannotTell[3..]}, so it would make searches worse. It may be another kind of model, or was converted wrongly. Name another one, or leave the 'Rerank' items out.", "Rerank Model");
    }
}
