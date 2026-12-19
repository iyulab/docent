using Docent.Core;
using Docent.Embeddings;
using Docent.Engine;
using Docent.Storage;

namespace Docent;

/// <summary>Opens or creates the instance a connection names. This is the one place that picks implementations.</summary>
internal static class InstanceOpener
{
    public static async Task<RecordCore> OpenAsync(ConnectionInfo connection, CancellationToken ct)
    {
        SqlDialect dialect = connection.IsPostgres ? new PostgresDialect(connection.DriverItems, connection.SchemaName) : new SqliteDialect(connection.Folder!);
        var store = new SqlRecordStore(dialect);
        IEmbedder? embedder = null;
        ISearchIndex? index = null;
        try
        {
            var facts = await store.ReadFactsAsync(ct).ConfigureAwait(false);

            // Before anything is created, so that a wrong connection string leaves nothing behind.
            var recorded = facts is { State: InstanceFacts.Ready } ? facts.Space : null;
            embedder = await EmbedderFactory.CreateAsync(connection, recorded, store.Location, ct).ConfigureAwait(false);
            index = new FluxIndexSearch(dialect, embedder.Space);
            if (recorded is null)
            {
                await using (await store.LockCreationAsync(ct).ConfigureAwait(false))
                {
                    facts = await store.ReadFactsAsync(ct).ConfigureAwait(false);
                    if (facts is not { State: InstanceFacts.Ready })
                    {
                        facts = new InstanceFacts(InstanceFacts.CurrentFormat, InstanceFacts.Creating, embedder.Space, connection.LimitsForCreation());
                        await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                        await index.ProvisionAsync(ct).ConfigureAwait(false);
                        facts = facts with { State = InstanceFacts.Ready };
                        await store.WriteFactsAsync(facts, ct).ConfigureAwait(false);
                        return new RecordCore(store, index, embedder, facts);
                    }
                }
            }

            if (!facts!.Space.IsSameSpaceAs(embedder.Space)) throw EmbedderFactory.SpaceMismatch(store.Location, facts.Space, embedder.Space.ToString());
            connection.CheckLimits(facts.Limits);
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
