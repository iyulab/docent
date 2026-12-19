using System.Data.Common;
using System.Globalization;
using Docent.Core;

namespace Docent;

/// <summary>
/// A parsed connection string. It says where the instance is and which resources reach it; it is the only
/// configuration docent takes. Messages name its items, never their values.
/// </summary>
internal sealed class ConnectionInfo
{
    private const string Store = "Store", DataSource = "Data Source", Schema = "Schema", Endpoint = "Endpoint",
        Embedding = "Embedding", Model = "Model", EmbeddingEndpoint = "Embedding Endpoint", EmbeddingKey = "Embedding Key", Dimensions = "Dimensions",
        QueryPrefix = "Query Prefix", PassagePrefix = "Passage Prefix",
        MaxText = "Max Text Length", MaxBatch = "Max Batch Size", MaxResults = "Max Results", MaxQuery = "Max Query Length", MaxPassage = "Max Passage Length";

    private static readonly string[] Own = [Store, DataSource, Schema, Endpoint, Embedding, Model, EmbeddingEndpoint, EmbeddingKey, Dimensions, QueryPrefix, PassagePrefix, MaxText, MaxBatch, MaxResults, MaxQuery, MaxPassage];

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

    public string? EmbeddingKeyValue => Get(EmbeddingKey);

    /// <summary>What the model expects in front of a query, or null.</summary>
    public string? QueryPrefixValue => Get(QueryPrefix);

    /// <summary>What the model expects in front of a text that is to be found, or null.</summary>
    public string? PassagePrefixValue => Get(PassagePrefix);

    public int? DimensionsValue { get; private init; }

    public int? MaxTextLength { get; private init; }

    public int? MaxBatchSize { get; private init; }

    public int? MaxResultCount { get; private init; }

    public int? MaxQueryLength { get; private init; }

    public int? MaxPassageLength { get; private init; }

    public static ConnectionInfo Parse(string connectionString)
    {
        var builder = new DbConnectionStringBuilder();
        try
        {
            builder.ConnectionString = connectionString;
        }
        catch (ArgumentException)
        {
            // The inner message can quote the string, and the string can hold a key.
            throw DocentException.Invalid("invalid_connection_string", "The connection string cannot be read. Write it as 'Item=value; Item=value', and put a value that contains ';' in quotes.");
        }

        var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string lowered in builder.Keys)
        {
            // The parser lowers names; messages show them as they were written.
            var at = connectionString.IndexOf(lowered, StringComparison.OrdinalIgnoreCase);
            var key = at < 0 ? lowered : connectionString.Substring(at, lowered.Length);
            var value = Convert.ToString(builder[lowered], CultureInfo.InvariantCulture) ?? "";
            if (Own.Contains(key, StringComparer.OrdinalIgnoreCase)) own[key] = value;
            else rest[key] = value;
        }

        string? Item(string name) => own.TryGetValue(name, out var v) && v.Length > 0 ? v : null;

        if (Item(Endpoint) is not null)
            throw Bad("remote_not_available", Endpoint, "connects to a docent server, which this version does not offer yet. Use 'Data Source' or 'Store=postgres' to run inside your process");

        var store = Item(Store)?.ToLowerInvariant() ?? "sqlite";
        if (store is not ("sqlite" or "postgres")) throw Bad("invalid_connection_item", Store, "must be 'sqlite' or 'postgres'");
        var postgres = store == "postgres";
        if (!postgres)
        {
            if (rest.Count > 0) throw Bad("unknown_connection_item", rest.Keys.First(), $"is not known. Known items: {string.Join(", ", Own)}");
            if (Item(DataSource) is null) throw Bad("missing_connection_item", DataSource, "is missing. Give the folder that holds the instance, for example 'Data Source=./docent-data', or use 'Store=postgres; Host=…'");
            if (Item(Schema) is not null) throw Bad("invalid_connection_item", Schema, "applies to 'Store=postgres' only");
        }
        else if (Item(DataSource) is not null)
        {
            throw Bad("invalid_connection_item", DataSource, "applies to 'Store=sqlite' only; give 'Host', 'Database' and so on for PostgreSQL");
        }

        var schema = Item(Schema) ?? "docent";
        if (schema.Length > 40 || !schema.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') || char.IsDigit(schema[0]))
            throw Bad("invalid_connection_item", Schema, "must be 1 to 40 lower-case letters, digits or '_', not starting with a digit");

        var provider = Item(Embedding)?.ToLowerInvariant();
        if (provider is not (null or "local" or "openai" or "deterministic"))
            throw Bad("invalid_connection_item", Embedding, "must be 'local', 'openai' or 'deterministic'");

        if (provider != "openai" && (Item(QueryPrefix) is not null ? QueryPrefix : Item(PassagePrefix) is not null ? PassagePrefix : null) is { } misplaced)
            throw Bad("invalid_connection_item", misplaced, "applies to 'Embedding=openai' only; a local model brings its own");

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
        }.With(own);

        int? Whole(string name)
        {
            if (Item(name) is not { } text) return null;
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? number
                : throw Bad("invalid_connection_item", name, "must be a whole number above 0");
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

    public DocentException MissingEmbedding(EmbeddingSpace? existing) => Bad("missing_connection_item", Embedding,
        "is missing. Say which model turns text into vectors: 'Embedding=local; Model=<model file>', 'Embedding=openai; Embedding Endpoint=<url>; Model=<name>; Dimensions=<n>' or, for tests, 'Embedding=deterministic'"
        + (existing is null ? "" : $". This instance was built with '{existing}'"));

    public DocentException MissingItem(string name, string why) => Bad("missing_connection_item", name, $"is missing. {why}");

    public DocentException InvalidItem(string name, string why) => Bad("invalid_connection_item", name, why);

    private static DocentException Bad(string rule, string item, string why) =>
        DocentException.Invalid(rule, $"The connection string item '{item}' {why}.", item);

    private ConnectionInfo With(Dictionary<string, string> own)
    {
        foreach (var (key, value) in own) _own[key] = value;
        return this;
    }

    private string? Get(string name) => _own.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
}
