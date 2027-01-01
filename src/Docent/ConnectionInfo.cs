using System.Globalization;
using Docent.Core;
using Docent.Pages;
using Docent.Reranking;

namespace Docent;

/// <summary>
/// A parsed connection string. It says where the instance is and which resources reach it; it is the only
/// configuration docent takes. Messages name its items, never their values.
/// </summary>
internal sealed class ConnectionInfo
{
    private const string Store = "Store", DataSource = "Data Source", Schema = "Schema",
        Embedding = "Embedding", Model = "Model", EmbeddingEndpoint = "Embedding Endpoint", EmbeddingKey = "Embedding Key", Dimensions = "Dimensions",
        QueryPrefix = "Query Prefix", PassagePrefix = "Passage Prefix",
        Reranker = "Rerank", RerankEndpoint = "Rerank Endpoint", RerankModel = "Rerank Model", RerankKey = "Rerank Key", RerankDepth = "Rerank Depth", RerankTimeout = "Rerank Timeout",
        Reading = "Page Reading", ReadingEndpoint = "Page Reading Endpoint", ReadingModel = "Page Reading Model", ReadingKey = "Page Reading Key", ReadingLimit = "Page Reading Limit", ReadingTimeout = "Page Reading Timeout",
        MaxText = "Max Text Length", MaxBatch = "Max Batch Size", MaxResults = "Max Results", MaxQuery = "Max Query Length", MaxPassage = "Max Passage Length";

    private static readonly string[] Own = [Store, DataSource, Schema, Embedding, Model, EmbeddingEndpoint, EmbeddingKey, Dimensions, QueryPrefix, PassagePrefix, Reranker, RerankEndpoint, RerankModel, RerankKey, RerankDepth, RerankTimeout,
        Reading, ReadingEndpoint, ReadingModel, ReadingKey, ReadingLimit, ReadingTimeout, MaxText, MaxBatch, MaxResults, MaxQuery, MaxPassage];

    private readonly Dictionary<string, string> _own = new(StringComparer.OrdinalIgnoreCase);

    private ConnectionInfo()
    {
    }

    public bool IsPostgres { get; private init; }

    public string? Folder { get; private init; }

    public string SchemaName { get; private init; } = "docent";

    /// <summary>The items docent does not know, which belong to the PostgreSQL driver.</summary>
    public IReadOnlyDictionary<string, string> DriverItems { get; private init; } = new Dictionary<string, string>();

    public string? Provider { get; private init; }

    public string? ModelValue => Get(Model);

    public string? EmbeddingEndpointValue => Get(EmbeddingEndpoint);

    public string? EmbeddingKeyValue => Secret(EmbeddingKey);

    /// <summary>What the model expects in front of a query, or null.</summary>
    public string? QueryPrefixValue => Get(QueryPrefix);

    /// <summary>What the model expects in front of a text that is to be found, or null.</summary>
    public string? PassagePrefixValue => Get(PassagePrefix);

    public int? DimensionsValue { get; private init; }

    /// <summary>The reranker the connection string names; null when it names none.</summary>
    public RerankItems? Rerank()
    {
        var kind = Get(Reranker)?.ToLowerInvariant();
        if (kind is not (null or "local")) throw InvalidItem(Reranker, "must be 'local', for a model in this process. For a server leave it out and give 'Rerank Endpoint'");
        var (depth, wait) = (RerankDepthValue ?? RerankItems.StandardDepth, RerankTimeoutValue is { } seconds ? TimeSpan.FromSeconds(seconds) : RerankItems.StandardTimeout);
        if (kind == "local")
        {
            if (new[] { RerankEndpoint, RerankKey }.FirstOrDefault(item => Get(item) is not null) is { } misplaced) throw InvalidItem(misplaced, "applies to a server only, and 'Rerank=local' asks for a model in this process");
            return new RerankItems(null, null, Get(RerankModel) ?? throw MissingItem(RerankModel, "'Rerank=local' needs the folder of the model"), depth, wait);
        }

        if (Get(RerankEndpoint) is not { } endpoint)
        {
            return new[] { RerankModel, RerankKey, RerankDepth, RerankTimeout }.FirstOrDefault(item => Get(item) is not null) is { } alone
                ? throw ConnectionItems.Bad("missing_connection_item", RerankEndpoint, $"is missing, but '{alone}' is there. Give the server's base address, for example http://localhost:8080/v1, or say 'Rerank=local' for a model in this process")
                : null;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw InvalidItem(RerankEndpoint, "must be an http or https address");
        return new RerankItems(endpoint, Secret(RerankKey), Get(RerankModel) ?? throw MissingItem(RerankModel, "'Rerank Endpoint' needs the model's name as the server knows it"), depth, wait);
    }

    /// <summary>What reads the pages that are pictures; null when the connection string says nothing about it.</summary>
    public PageReadingItems? PageReading()
    {
        var kind = Get(Reading)?.ToLowerInvariant();
        if (kind is null)
        {
            return new[] { ReadingEndpoint, ReadingModel, ReadingKey, ReadingLimit, ReadingTimeout }.FirstOrDefault(item => Get(item) is not null) is { } alone
                ? throw ConnectionItems.Bad("missing_connection_item", Reading, $"is missing, but '{alone}' is there. Say 'local' for a model in this process or 'openai' for a server")
                : null;
        }

        if (kind is not ("local" or "openai")) throw InvalidItem(Reading, "must be 'local' or 'openai'");
        var (limit, wait) = (ReadingLimitValue ?? PictureReading.StandardLimit, ReadingTimeoutValue is { } seconds ? TimeSpan.FromSeconds(seconds) : kind == "local" ? PictureReading.StandardLocalTimeout : HttpPageReader.StandardTimeout);
        if (kind == "local")
        {
            if (new[] { ReadingEndpoint, ReadingKey }.FirstOrDefault(item => Get(item) is not null) is { } misplaced) throw InvalidItem(misplaced, "applies to 'Page Reading=openai' only");
            return new PageReadingItems(null, null, Get(ReadingModel) ?? throw MissingItem(ReadingModel, "'Page Reading=local' needs the folder of the model"), limit, wait);
        }

        var endpoint = Get(ReadingEndpoint) ?? throw MissingItem(ReadingEndpoint, "'Page Reading=openai' needs the server's base address, for example http://localhost:8080/v1");
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw InvalidItem(ReadingEndpoint, "must be an http or https address");
        return new PageReadingItems(endpoint, Secret(ReadingKey), Get(ReadingModel) ?? throw MissingItem(ReadingModel, "'Page Reading=openai' needs the name of a model that takes pictures, as the server knows it"), limit, wait);
    }

    /// <summary>A key travels in a header, which holds nothing but the plain characters.</summary>
    private string? Secret(string item) =>
        Get(item) is not { } key ? null : key.All(c => c is > ' ' and <= '~') ? key : throw InvalidItem(item, "holds a space, a line break or a letter beyond ASCII, which no key has");

    private int? ReadingLimitValue { get; init; }

    private int? ReadingTimeoutValue { get; init; }

    private int? RerankDepthValue { get; init; }

    private int? RerankTimeoutValue { get; init; }

    public int? MaxTextLength { get; private init; }

    public int? MaxBatchSize { get; private init; }

    public int? MaxResultCount { get; private init; }

    public int? MaxQueryLength { get; private init; }

    public int? MaxPassageLength { get; private init; }

    public static ConnectionInfo Parse(string connectionString)
    {
        var items = ConnectionItems.Parse(connectionString);
        var own = items.Where(i => Own.Contains(i.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var rest = items.Where(i => !own.ContainsKey(i.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        string? Item(string name) => own.TryGetValue(name, out var v) && v.Length > 0 ? v : null;

        var store = Item(Store)?.ToLowerInvariant() ?? "sqlite";
        if (store is not ("sqlite" or "postgres")) throw ConnectionItems.Bad("invalid_connection_item", Store, "must be 'sqlite' or 'postgres'");
        var postgres = store == "postgres";
        if (!postgres)
        {
            if (rest.Count > 0) throw ConnectionItems.Bad("unknown_connection_item", rest.Keys.First(), $"is not known. Known items: {string.Join(", ", Own)}");
            if (Item(DataSource) is null) throw ConnectionItems.Bad("missing_connection_item", DataSource, "is missing. Give the folder that holds the instance, for example 'Data Source=./docent-data', or use 'Store=postgres; Host=…'");
            if (Item(Schema) is not null) throw ConnectionItems.Bad("invalid_connection_item", Schema, "applies to 'Store=postgres' only");
        }
        else if (Item(DataSource) is not null)
        {
            throw ConnectionItems.Bad("invalid_connection_item", DataSource, "applies to 'Store=sqlite' only; give 'Host', 'Database' and so on for PostgreSQL");
        }

        var schema = Item(Schema) ?? "docent";
        if (schema.Length > 40 || !schema.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') || char.IsDigit(schema[0]))
            throw ConnectionItems.Bad("invalid_connection_item", Schema, "must be 1 to 40 lower-case letters, digits or '_', not starting with a digit");

        var provider = Item(Embedding)?.ToLowerInvariant();
        if (provider is not (null or "local" or "openai" or "deterministic"))
            throw ConnectionItems.Bad("invalid_connection_item", Embedding, "must be 'local', 'openai' or 'deterministic'");

        if (provider != "openai" && (Item(QueryPrefix) is not null ? QueryPrefix : Item(PassagePrefix) is not null ? PassagePrefix : null) is { } misplaced)
            throw ConnectionItems.Bad("invalid_connection_item", misplaced, "applies to 'Embedding=openai' only; a local model brings its own");

        return new ConnectionInfo
        {
            IsPostgres = postgres,
            Folder = Item(DataSource),
            SchemaName = schema,
            DriverItems = rest,
            Provider = provider,
            DimensionsValue = Whole(Dimensions),
            MaxTextLength = Whole(MaxText),
            MaxBatchSize = Whole(MaxBatch),
            MaxResultCount = Whole(MaxResults),
            MaxQueryLength = Whole(MaxQuery),
            MaxPassageLength = Whole(MaxPassage),
            RerankDepthValue = Whole(RerankDepth, 1000),
            RerankTimeoutValue = Whole(RerankTimeout, 3600),
            ReadingLimitValue = Whole(ReadingLimit),
            ReadingTimeoutValue = Whole(ReadingTimeout, 3600),
        }.With(own);

        int? Whole(string name, int most = int.MaxValue)
        {
            if (Item(name) is not { } text) return null;
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 && number <= most
                ? number
                : throw ConnectionItems.Bad("invalid_connection_item", name, most == int.MaxValue ? "must be a whole number above 0" : $"must be a whole number from 1 to {most}");
        }
    }

    /// <summary>The limits a new instance gets.</summary>
    public InstanceLimits LimitsForCreation() => new(
        MaxTextLength ?? DocentLimits.DefaultMaxTextLength,
        MaxBatchSize ?? DocentLimits.DefaultMaxBatchSize,
        MaxResultCount ?? DocentLimits.DefaultMaxResults,
        MaxQueryLength ?? DocentLimits.DefaultMaxQueryLength,
        MaxPassageLength ?? DocentLimits.DefaultMaxPassageLength);

    /// <summary>Refuses limits that contradict the ones the instance was created with.</summary>
    public void CheckLimits(InstanceLimits limits)
    {
        foreach (var (name, asked, has) in new[]
                 {
                     (MaxText, MaxTextLength, limits.MaxTextLength), (MaxBatch, MaxBatchSize, limits.MaxBatchSize),
                     (MaxResults, MaxResultCount, limits.MaxResults), (MaxQuery, MaxQueryLength, limits.MaxQueryLength),
                     (MaxPassage, MaxPassageLength, limits.MaxPassageLength),
                 })
        {
            if (asked is not null && asked != has)
                throw DocentException.Conflicting("instance_limit_mismatch", $"The connection string item '{name}' asks for {asked}, but the instance was created with {has}. Limits are fixed at creation; leave the item out.", name);
        }
    }

    public DocentException MissingEmbedding(EmbeddingSpace? existing) => ConnectionItems.Bad("missing_connection_item", Embedding,
        "is missing. Say which model turns text into vectors: 'Embedding=local; Model=<model file>', 'Embedding=openai; Embedding Endpoint=<url>; Model=<name>; Dimensions=<n>' or, for tests, 'Embedding=deterministic'"
        + (existing is null ? "" : $". This instance was built with '{existing}'"));

    public DocentException MissingItem(string name, string why) => ConnectionItems.Bad("missing_connection_item", name, $"is missing. {why}");

    public DocentException InvalidItem(string name, string why) => ConnectionItems.Bad("invalid_connection_item", name, why);

    private ConnectionInfo With(Dictionary<string, string> own)
    {
        foreach (var (key, value) in own) _own[key] = value;
        return this;
    }

    private string? Get(string name) => _own.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
}
