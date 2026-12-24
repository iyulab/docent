using Docent.Core;
using Docent.Embeddings;
using Docent.Engine;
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
    internal static async Task<RecordCore> OpenAsync(ConnectionInfo connection, Func<EmbeddingSpace?, string, Task<IEmbedder>> embedderFor, CancellationToken ct)
    {
        var dialect = DialectFor(connection);
        var store = new SqlRecordStore(dialect);
        IEmbedder? embedder = null;
        ISearchIndex? index = null;
        try
        {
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
                        facts = facts with { State = InstanceFacts.Ready };
                        await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                        return new RecordCore(store, index, embedder, facts);
                    }
                }
            }

            if (!facts!.Space.IsSameSpaceAs(embedder.Space)) throw EmbedderFactory.SpaceMismatch(store.Location, facts.Space, embedder.Space.ToString());
            connection.CheckLimits(facts.Limits);
            if (facts.Format < InstanceFacts.CurrentFormat)
            {
                // Earlier formats lack tables, not content: they are added, and the records stay as they are.
                await using (await store.LockCreationAsync(ct).ConfigureAwait(false))
                {
                    facts = facts with { Format = InstanceFacts.CurrentFormat };
                    await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                }
            }

            // The index keeps its vectors under the space's recorded name. The embedder may name the same space otherwise:
            // a local model is called after its folder, and a folder can be renamed.
            index = new FluxIndexSearch(dialect, facts.Space);
            await index.OpenAsync(ct).ConfigureAwait(false);
            return new RecordCore(store, index, embedder, facts);
        }
        catch
        {
            if (index is not null) await index.DisposeAsync().ConfigureAwait(false);
            if (embedder is not null) await embedder.DisposeAsync().ConfigureAwait(false);
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
