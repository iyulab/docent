using System.Data.Common;
using System.Globalization;
using System.Text.Json;

namespace Docent.Storage;

/// <summary>Runs statements and turns the database's failures into docent's.</summary>
internal abstract class SqlStore(SqlDialect dialect)
{
    protected SqlDialect Dialect { get; } = dialect;

    protected static string Json(IReadOnlyCollection<string> ids) => JsonSerializer.Serialize(ids);

    protected Task<int> Once(string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard(async () =>
    {
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        return await ExecuteAsync(connection, sql, values, ct).ConfigureAwait(false);
    });

    protected Task<long?> Scalar(string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct) => Guard(async () =>
    {
        long? value = null;
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, sql, values, ct).ConfigureAwait(false)) value = row.GetInt64(0);
        return value;
    });

    protected static async Task<int> ExecuteAsync(DbConnection connection, string sql, IReadOnlyList<(string, object?)> values, CancellationToken ct, DbTransaction? transaction = null)
    {
        await using var command = Command(connection, sql, values, transaction);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    protected static async IAsyncEnumerable<DbDataReader> QueryAsync(DbConnection connection, string sql, IReadOnlyList<(string, object?)> values, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, DbTransaction? transaction = null)
    {
        await using var command = Command(connection, sql, values, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) yield return reader;
    }

    private static DbCommand Command(DbConnection connection, string sql, IReadOnlyList<(string Name, object? Value)> values, DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    protected async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (DbException e) when (Dialect.IsRefusal(e))
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "store_refused", $"The {Dialect.Kind} store at {Dialect.Location} refused the operation (code {Code(e) ?? "unknown"}). Check the connection string's address, credentials and privileges.", "Store", null, e);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            throw DocentException.NotAvailable("store_unavailable", $"The {Dialect.Kind} store at {Dialect.Location} {(e is DbException d && Code(d) is { } code ? $"{(IsFull(d) ? "has no room left on its disk" : "did not answer")} (code {code})" : "did not answer")}.", e, "Store");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "store_refused", $"The folder {Dialect.Location} cannot be used for an instance: {e.GetType().Name}.", "Data Source", null, e);
        }
    }

    /// <summary>Whether the disk of the store is full. SQLite also says so when it cannot make room for the file it shares between connections.</summary>
    internal static bool IsFull(DbException e) => e is Microsoft.Data.Sqlite.SqliteException s ? s.SqliteErrorCode == 13 || s.SqliteExtendedErrorCode == NoSharedRoom : e.SqlState == "53100";

    // SQLITE_IOERR_SHMSIZE
    private const int NoSharedRoom = 4874;

    internal static string? Code(DbException e) => e.SqlState ?? (e is Microsoft.Data.Sqlite.SqliteException s ? s.SqliteErrorCode.ToString(CultureInfo.InvariantCulture) : null);
}
