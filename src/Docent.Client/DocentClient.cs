using Docent.Core;
using Docent.Remote;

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

    internal const string EnginePackage = "Docent";

    private readonly IDocentInstance _instance;

    internal DocentClient(IDocentInstance instance)
    {
        _instance = instance;
        Collections = new DocentCollections(instance, instance.OwnNamespace);
    }

    /// <summary>The collections of the default namespace or, on a server, of the namespace the key belongs to.</summary>
    public DocentCollections Collections { get; }

    /// <summary>The vectors this instance holds.</summary>
    public EmbeddingSpace EmbeddingSpace => _instance.Space;

    /// <summary>
    /// Opens the instance a connection string names, creating it when there is none, for example
    /// <c>Data Source=./docent-data; Embedding=local; Model=./models/multilingual-e5-small</c> or
    /// <c>Store=postgres; Host=db; Database=app; Username=app; Password=…; Embedding=openai; Embedding Endpoint=http://models/v1; Model=bge-m3; Dimensions=1024</c>.
    /// With <c>Endpoint=http://docent:8080; Key=…</c> it connects to a docent server instead, and everything else stays the same.
    /// An instance inside the process needs the package <c>Docent</c>.
    /// </summary>
    /// <param name="connectionString">Where the instance is and how to reach its embedding model.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    /// <exception cref="DocentException">An item of the connection string is missing or wrong, or contradicts the instance.</exception>
    public static async Task<DocentClient> OpenAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var items = ConnectionItems.Parse(connectionString);
        if (items.TryGetValue(RemoteConnection.Endpoint, out var endpoint) && endpoint.Length > 0)
            return new DocentClient(await RemoteInstance.OpenAsync(RemoteConnection.From(items), cancellationToken).ConfigureAwait(false));
        var engine = Satellite.Find<IEngine>(EnginePackage) ?? throw DocentException.Conflicting("missing_package",
            $"The connection string asks for an instance inside this process, but the package {EnginePackage} is not part of this application. Add it, or connect to a server with 'Endpoint=…; Key=…'.", EnginePackage);
        return new DocentClient(await engine.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The collections of one namespace. Namespaces keep tenants apart: the same collection name and record ID in two
    /// namespaces are different things, and no operation crosses them.
    /// </summary>
    /// <param name="key">Any text; docent does not interpret it. It needs no declaration.</param>
    /// <exception cref="DocentException"><c>other_namespace</c> on a server, when the connection's key belongs to another namespace.</exception>
    public DocentCollections Namespace(string key)
    {
        Rules.Namespace(key);
        _instance.CheckNamespace(key);
        return new DocentCollections(_instance, key);
    }

    /// <summary>Describes the instance from what it knows about itself; on a server, the namespace the key belongs to. Never contains secrets.</summary>
    public Task<InstanceDescription> DescribeAsync(CancellationToken cancellationToken = default) => _instance.DescribeAsync(cancellationToken);

    /// <summary>How far the search index has followed the stored records, over the whole instance or, on a server, over the namespace the key belongs to.</summary>
    public Task<SyncStatus> SyncStatusAsync(CancellationToken cancellationToken = default) => _instance.SyncStatusAsync(null, cancellationToken);

    /// <summary>
    /// Loads into the index whatever it is behind on, and removes what deleted collections left there. Safe to run at
    /// any time and from several processes.
    /// </summary>
    public Task<ReconcileResult> ReconcileAsync(CancellationToken cancellationToken = default) => _instance.ReconcileAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _instance.DisposeAsync();
}

/// <summary>The collections of one namespace.</summary>
public sealed class DocentCollections
{
    private readonly IDocentInstance _instance;

    internal DocentCollections(IDocentInstance instance, string ns)
    {
        _instance = instance;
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
        var (row, created) = await _instance.EnsureAsync(Namespace, name, builder.DescriptionText, builder.Attributes, cancellationToken).ConfigureAwait(false);
        return new DocentCollection(_instance, row, created);
    }

    /// <summary>Gets a collection that exists, with the attributes the instance knows.</summary>
    /// <exception cref="DocentException"><c>collection_not_found</c> when there is none.</exception>
    public async Task<DocentCollection> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        Rules.CollectionName(name);
        return new DocentCollection(_instance, await _instance.GetCollectionAsync(Namespace, name, cancellationToken).ConfigureAwait(false), false);
    }

    /// <summary>Lists the namespace's collections by name.</summary>
    public Task<IReadOnlyList<CollectionInfo>> ListAsync(CancellationToken cancellationToken = default) => _instance.ListCollectionsAsync(Namespace, cancellationToken);

    /// <summary>Deletes a collection with all its records and documents. A collection created later under the same name starts empty.</summary>
    /// <param name="name">The collection's name.</param>
    /// <param name="confirm">The name once more, to show that it is meant.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="DocentException"><c>confirmation_required</c> when <paramref name="confirm"/> is not the name.</exception>
    public Task DeleteAsync(string name, string? confirm = null, CancellationToken cancellationToken = default) =>
        _instance.DeleteCollectionAsync(Namespace, name, confirm, cancellationToken);
}

/// <summary>A collection of records that share a closed dictionary of attributes.</summary>
public sealed class DocentCollection
{
    private readonly IDocentInstance _instance;
    private readonly CollectionRow _row;

    internal DocentCollection(IDocentInstance instance, CollectionRow row, bool created)
    {
        Documents = new DocentDocuments(instance, row);
        _instance = instance;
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
        return _instance.PutAsync(_row, [.. records], cancellationToken);
    }

    /// <summary>Stores one record and makes it searchable.</summary>
    /// <inheritdoc cref="PutAsync(IEnumerable{DocentRecord}, CancellationToken)"/>
    public async Task<PutResult> PutAsync(DocentRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return (await _instance.PutAsync(_row, [record], cancellationToken).ConfigureAwait(false))[0];
    }

    /// <summary>Reads a record as it is stored now; null when there is none with this ID.</summary>
    public Task<StoredRecord?> GetAsync(string id, CancellationToken cancellationToken = default) => _instance.GetAsync(_row, id, cancellationToken);

    /// <summary>Deletes a record; false when there was none with this ID.</summary>
    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default) => _instance.DeleteAsync(_row, id, cancellationToken);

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
        return _instance.SearchAsync(_row, request, cancellationToken);
    }

    /// <summary>How far the search index has followed this collection's records and documents.</summary>
    public Task<SyncStatus> SyncStatusAsync(CancellationToken cancellationToken = default) => _instance.SyncStatusAsync(_row, cancellationToken);
}
