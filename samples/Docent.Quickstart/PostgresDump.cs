using System.Data.Common;
using System.Text;
using Npgsql;

namespace Docent.Quickstart;

/// <summary>Reads all that an instance in PostgreSQL has stored, as text.</summary>
internal static class PostgresDump
{
    public static async Task<byte[][]> ReadAsync(string connection)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connection };
        var schema = (string)builder["Schema"];
        foreach (var item in new[] { "Store", "Schema" }) builder.Remove(item);
        await using var source = NpgsqlDataSource.Create(builder.ConnectionString);
        var tables = new List<string>();
        await using (var list = source.CreateCommand($"SELECT quote_ident(schemaname) || '.' || quote_ident(tablename) FROM pg_tables WHERE schemaname IN ('{schema}', '{schema}_engine')"))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var all = new List<byte[]>();
        foreach (var table in tables)
        {
            await using var rows = source.CreateCommand($"SELECT string_agg(t::text, E'\\n') FROM {table} t");
            all.Add(Encoding.UTF8.GetBytes(await rows.ExecuteScalarAsync() as string ?? ""));
        }

        return [.. all];
    }
}
