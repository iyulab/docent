using System.Data.Common;
using Npgsql;

namespace Docent.Storage;

/// <summary>An instance in a PostgreSQL database: the records in one schema, the index in another beside it.</summary>
internal sealed class PostgresDialect : SqlDialect
{
    private readonly string _schema;
    private readonly NpgsqlDataSource _source;
    private readonly NpgsqlConnectionStringBuilder _index;

    public PostgresDialect(IReadOnlyDictionary<string, string> items, string schema)
    {
        var builder = new NpgsqlConnectionStringBuilder();
        foreach (var (key, value) in items)
        {
            try
            {
                builder[key] = value;
            }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidCastException or OverflowException)
            {
                var known = builder.ContainsKey(key);
                throw DocentException.Invalid(known ? "invalid_connection_item" : "unknown_connection_item",
                    $"The connection string item '{key}' {(known ? "has a value PostgreSQL's driver cannot use" : "is known neither to docent nor to PostgreSQL's driver")}.", key);
            }
        }

        if (string.IsNullOrEmpty(builder.Host))
            throw DocentException.Invalid("missing_connection_item", "The connection string item 'Host' is missing. 'Store=postgres' needs the database server's address.", "Host");
        if (!string.IsNullOrEmpty(builder.SearchPath))
            throw DocentException.Invalid("invalid_connection_item", "The connection string item 'Search Path' is docent's to set. Use 'Schema' to choose where the instance lives.", "Search Path");
        builder.PersistSecurityInfo = false;
        _schema = schema;
        _source = NpgsqlDataSource.Create(builder);
        _index = builder;
        Location = $"{builder.Host}:{builder.Port}/{builder.Database ?? builder.Username} (schema {schema})";
        IndexSchema = schema + "_engine";
    }

    public string IndexSchema { get; }

    /// <summary>The connection string of the index. It holds secrets: never show it.</summary>
    public async Task<string> IndexConnectionStringAsync(CancellationToken ct)
    {
        var home = await ExtensionSchemaAsync(ct).ConfigureAwait(false);
        return new NpgsqlConnectionStringBuilder(_index.ConnectionString) { SearchPath = $"{IndexSchema},{home}" }.ConnectionString;
    }

    /// <summary>The schema of the vector extension, quoted.</summary>
    private async Task<string> ExtensionSchemaAsync(CancellationToken ct)
    {
        await using var command = _source.CreateCommand("SELECT quote_ident(n.nspname) FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'vector'");
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "public";
    }

    /// <summary>Makes an empty place for the index.</summary>
    public async Task PrepareIndexAsync(CancellationToken ct)
    {
        // The extension belongs to the whole database, so instances created side by side take turns: PostgreSQL's
        // IF NOT EXISTS fails when two sessions create it at once. The statements run as one transaction.
        await using var command = _source.CreateCommand(
            $"SELECT pg_advisory_xact_lock(hashtextextended('docent:extension', 0)); CREATE EXTENSION IF NOT EXISTS vector SCHEMA public; DROP SCHEMA IF EXISTS {IndexSchema} CASCADE; CREATE SCHEMA {IndexSchema}");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override string Kind => "postgres";

    public override string Location { get; }

    public override string Prefix => _schema + ".";

    public override string Now => "EXTRACT(EPOCH FROM clock_timestamp())::double precision";

    public override string ShareLock => "FOR SHARE";

    public override string SkipLocked => "FOR UPDATE SKIP LOCKED";

    public override string Bytes => "BYTEA";

    public override string HasColumn(string table, string column) => $"SELECT 1 FROM pg_attribute WHERE attrelid = '{_schema}.{table}'::regclass AND attname = '{column}' AND NOT attisdropped";

    public override string Strings(string parameter) => $"(SELECT jsonb_array_elements_text({parameter}::jsonb))";

    public override string Holds(string column, string parameter) => $"position({parameter} IN lower({column} COLLATE \"C\")) > 0";

    public override async Task<bool> ExistsAsync(CancellationToken ct)
    {
        await using var command = _source.CreateCommand($"SELECT to_regclass('{_schema}.instance') IS NOT NULL");
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    public override async Task PrepareAsync(CancellationToken ct)
    {
        await using var command = _source.CreateCommand($"CREATE SCHEMA IF NOT EXISTS {_schema}");
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken ct) => await _source.OpenConnectionAsync(ct).ConfigureAwait(false);

    public override async Task ReclaimAsync(string table, CancellationToken ct)
    {
        await using var command = _source.CreateCommand($"""
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM {table}) AND pg_total_relation_size('{table}') > 65536 THEN
                    LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE;
                    IF NOT EXISTS (SELECT 1 FROM {table}) THEN TRUNCATE {table}; END IF;
                END IF;
            END $$
            """);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct)
    {
        var connection = await _source.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            // Held to the end of the transaction, which the caller ends by disposing the connection.
            await using var command = connection.CreateCommand();
            command.CommandText = $"BEGIN; SELECT pg_advisory_xact_lock(hashtextextended('docent:{_schema}', 0))";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Authentication, missing database, missing privilege, missing object, unsupported feature.
    public override bool IsRefusal(DbException e) =>
        e is PostgresException { SqlState: var state } && (state.StartsWith("28", StringComparison.Ordinal) || state.StartsWith("3D", StringComparison.Ordinal) || state.StartsWith("42", StringComparison.Ordinal) || state.StartsWith("0A", StringComparison.Ordinal));

    public override ValueTask DisposeAsync() => _source.DisposeAsync();
}
