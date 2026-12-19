using Docent.Core;
using Docent.Embeddings;
using Docent.Engine;
using Docent.Storage;

namespace Docent;

/// <summary>
/// An open docent instance. The connection string says everything: where the instance is and which model turns text
/// into vectors. The instance itself keeps its collections, their attributes and its embedding space, so any program
/// with the connection string sees the same thing. Safe to use from many threads at once.
/// </summary>
public sealed class DocentClient : IAsyncDisposable
{
    /// <summary>The namespace <see cref="Collections"/> works in.</summary>
    public const string DefaultNamespace = "default";

    private readonly RecordCore _core;

    internal DocentClient(RecordCore core)
    {
        _core = core;
        Collections = new DocentCollections(core, DefaultNamespace);
    }

    /// <summary>The collections of the default namespace.</summary>
    public DocentCollections Collections { get; }

    /// <summary>The vectors this instance holds.</summary>
    public EmbeddingSpace EmbeddingSpace => _core.Facts.Space;

    /// <summary>
    /// Opens the instance a connection string names, creating it when there is none, for example
    /// <c>Data Source=./docent-data; Embedding=local; Model=./models/multilingual-e5-small</c> or
    /// <c>Store=postgres; Host=db; Database=app; Username=app; Password=…; Embedding=openai; Embedding Endpoint=http://models/v1; Model=bge-m3; Dimensions=1024</c>.
    /// </summary>
    /// <param name="connectionString">Where the instance is and how to reach its embedding model.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    /// <exception cref="DocentException">An item of the connection string is missing or wrong, or contradicts the instance.</exception>
    public static async Task<DocentClient> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return new DocentClient(await InstanceOpener.OpenAsync(ConnectionInfo.Parse(connectionString), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The collections of one namespace. Namespaces keep tenants apart: the same collection name and record ID in two
    /// namespaces are different things, and no operation crosses them.
    /// </summary>
    /// <param name="key">Any text; docent does not interpret it. It needs no declaration.</param>
    public DocentCollections Namespace(string key)
    {
        Rules.Namespace(key);
        return new DocentCollections(_core, key);
    }

    /// <summary>Describes the instance from what it knows about itself. Never contains secrets.</summary>
    public async Task<InstanceDescription> DescribeAsync(CancellationToken cancellationToken = default)
    {
        var rows = await _core.Store.ListCollectionsAsync(null, cancellationToken).ConfigureAwait(false);
        var documents = await _core.Store.Documents.CountAsync(null, cancellationToken).ConfigureAwait(false);
        return new InstanceDescription(_core.Store.Location, _core.Store.Kind, _core.Facts.Format, _core.Facts.Space, [.. rows.Select(r => CollectionInfo.From(r, documents.GetValueOrDefault(r.Uid)))]);
    }

    /// <summary>How far the search index has followed the stored records, over the whole instance.</summary>
    public Task<SyncStatus> SyncStatusAsync(CancellationToken cancellationToken = default) => _core.SyncStatusAsync(null, cancellationToken);

    /// <summary>
    /// Loads into the index whatever it is behind on, and removes what deleted collections left there. Safe to run at
    /// any time and from several processes.
    /// </summary>
    public Task<ReconcileResult> ReconcileAsync(CancellationToken cancellationToken = default) => _core.ReconcileAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _core.DisposeAsync();
}

/// <summary>The collections of one namespace.</summary>
public sealed class DocentCollections
{
    private readonly RecordCore _core;

    internal DocentCollections(RecordCore core, string ns)
    {
        _core = core;
        Namespace = ns;
    }

    /// <summary>The namespace's key.</summary>
    public string Namespace { get; }

    /// <summary>
    /// Declares a collection: creates it, or returns the existing one if its attributes are the same.
    /// </summary>
    /// <param name="name">The collection's name.</param>
    /// <param name="declare">Declares its attributes.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DocentException"><c>collection_declared_differently</c> when it exists with other attributes.</exception>
    public async Task<DocentCollection> EnsureAsync(string name, Action<CollectionBuilder>? declare = null, CancellationToken cancellationToken = default)
    {
        var builder = new CollectionBuilder();
        declare?.Invoke(builder);
        var (row, created) = await _core.EnsureAsync(Namespace, name, builder.DescriptionText, builder.Attributes, cancellationToken).ConfigureAwait(false);
        return new DocentCollection(_core, row, created);
    }

    /// <summary>Gets a collection that exists, with the attributes the instance knows.</summary>
    /// <exception cref="DocentException"><c>collection_not_found</c> when there is none.</exception>
    public async Task<DocentCollection> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        Rules.CollectionName(name);
        var row = await _core.Store.FindCollectionAsync(Namespace, name, cancellationToken).ConfigureAwait(false) ?? throw RecordCore.Missing(name);
        return new DocentCollection(_core, row, false);
    }

    /// <summary>Lists the namespace's collections by name.</summary>
    public async Task<IReadOnlyList<CollectionInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var rows = await _core.Store.ListCollectionsAsync(Namespace, cancellationToken).ConfigureAwait(false);
        var documents = await _core.Store.Documents.CountAsync(null, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => CollectionInfo.From(r, documents.GetValueOrDefault(r.Uid)))];
    }

    /// <summary>Deletes a collection with all its records and documents. A collection created later under the same name starts empty.</summary>
    /// <param name="name">The collection's name.</param>
    /// <param name="confirm">The name once more, to show that it is meant.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DocentException"><c>confirmation_required</c> when <paramref name="confirm"/> is not the name.</exception>
    public Task DeleteAsync(string name, string? confirm = null, CancellationToken cancellationToken = default) =>
        _core.DeleteCollectionAsync(Namespace, name, confirm, cancellationToken);
}

/// <summary>A collection of records that share a closed dictionary of attributes.</summary>
public sealed class DocentCollection
{
    private readonly RecordCore _core;
    private readonly CollectionRow _row;

    internal DocentCollection(RecordCore core, CollectionRow row, bool created)
    {
        Documents = new DocentDocuments(core.Documents, row);
        _core = core;
        _row = row;
        WasCreated = created;
    }

    /// <summary>The collection's name.</summary>
    public string Name => _row.Name;

    /// <summary>What the collection is for, if it was said.</summary>
    public string? Description => _row.Description;

    /// <summary>The declared attributes.</summary>
    public IReadOnlyList<AttributeDefinition> Attributes => _row.Attributes;

    /// <summary>Whether the call that returned this collection created it.</summary>
    public bool WasCreated { get; }

    /// <summary>
    /// The collection's documents: files that are read, cut into passages and found with their place. They share the
    /// collection's attributes, and live beside its records: neither search finds the other's.
    /// </summary>
    public DocentDocuments Documents { get; }

    /// <summary>
    /// Stores records and makes them searchable. The batch is stored as a whole or, if any record breaks a rule, not at
    /// all. When storing succeeds but the index cannot follow, nothing is thrown: the result says so, record by record,
    /// and putting the same records again finishes the work.
    /// </summary>
    /// <returns>One result per record, in the order given.</returns>
    /// <exception cref="DocentException">A record breaks a rule; <see cref="DocentException.Index"/> says which.</exception>
    public Task<IReadOnlyList<PutResult>> PutAsync(IEnumerable<DocentRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        return _core.PutAsync(_row, [.. records], cancellationToken);
    }

    /// <summary>Stores one record and makes it searchable.</summary>
    /// <inheritdoc cref="PutAsync(IEnumerable{DocentRecord}, CancellationToken)"/>
    public async Task<PutResult> PutAsync(DocentRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return (await _core.PutAsync(_row, [record], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <summary>Reads a record as it is stored now; null when there is none with this ID.</summary>
    public Task<StoredRecord?> GetAsync(string id, CancellationToken cancellationToken = default) => _core.GetAsync(_row, id, cancellationToken);

    /// <summary>Deletes a record; false when there was none with this ID.</summary>
    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default) => _core.DeleteAsync(_row, id, cancellationToken);

    /// <summary>Finds records by meaning and by words.</summary>
    /// <param name="query">What to look for.</param>
    /// <param name="top">How many results to return at most.</param>
    /// <param name="where">Conditions on attributes; all must hold. Several values for a multi attribute mean «has all of them».</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public Task<SearchResult> SearchAsync(string query, int top = 10, IDictionary<string, object>? where = null, CancellationToken cancellationToken = default) =>
        SearchAsync(where is null ? new SearchRequest(query) { Top = top } : new SearchRequest(query) { Top = top, Where = where }, cancellationToken);

    /// <summary>Finds records by meaning and by words.</summary>
    public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _core.SearchAsync(_row, request, cancellationToken);
    }

    /// <summary>How far the search index has followed this collection's records and documents.</summary>
    public Task<SyncStatus> SyncStatusAsync(CancellationToken cancellationToken = default) => _core.SyncStatusAsync(_row, cancellationToken);
}
