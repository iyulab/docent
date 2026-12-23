using Npgsql;
using Xunit;

namespace Docent.Tests;

public sealed class CreationTests(PostgresServer server)
{
    [Fact]
    public async Task Instances_created_at_once_in_an_empty_database_do_not_disturb_each_other()
    {
        var database = "d" + Guid.NewGuid().ToString("N")[..12];
        await using var source = NpgsqlDataSource.Create(await server.ConnectionStringAsync());
        await using (var create = source.CreateCommand($"CREATE DATABASE {database}")) await create.ExecuteNonQueryAsync();
        var place = new NpgsqlConnectionStringBuilder(await server.ConnectionStringAsync()) { Database = database, Pooling = false }.ConnectionString;

        var instances = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            DocentClient.OpenAsync($"Store=postgres;Schema=s{i};{place};{Store.Deterministic}")));

        foreach (var instance in instances) await instance.DisposeAsync();
        await using var drop = source.CreateCommand($"DROP DATABASE {database} WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }

    /// <summary>The database may already serve another program that uses the same engine, with its tables where they go by default.</summary>
    [Fact]
    public async Task An_instance_leaves_the_engine_tables_of_another_program_alone()
    {
        var database = "d" + Guid.NewGuid().ToString("N")[..12];
        await using var source = NpgsqlDataSource.Create(await server.ConnectionStringAsync());
        await using (var create = source.CreateCommand($"CREATE DATABASE {database}")) await create.ExecuteNonQueryAsync();
        var place = new NpgsqlConnectionStringBuilder(await server.ConnectionStringAsync()) { Database = database, Pooling = false }.ConnectionString;
        await using (await DocentClient.OpenAsync($"Store=postgres;Schema=model;{place};{Store.Deterministic}"))
        {
        }

        await using var inside = NpgsqlDataSource.Create(place);
        var tables = await ColumnAsync(inside, "SELECT tablename::text FROM pg_tables WHERE schemaname = 'model_engine' ORDER BY 1");
        Assert.NotEmpty(tables);
        foreach (var table in tables)
        {
            await using var copy = inside.CreateCommand($"CREATE TABLE public.\"{table}\" (LIKE model_engine.\"{table}\" INCLUDING ALL)");
            await copy.ExecuteNonQueryAsync();
        }

        // Neither an instance that was there first nor a new one uses them.
        foreach (var schema in new[] { "model", "mine" })
        {
            await using (var docent = await DocentClient.OpenAsync($"Store=postgres;Schema={schema};{place};{Store.Deterministic}"))
            {
                var notes = await docent.Collections.EnsureAsync("notes");
                Assert.Equal(IndexState.Current, (await notes.PutAsync(new DocentRecord("a", "budget"))).Index);
                Assert.Single((await notes.SearchAsync("budget")).Hits);
            }

            await using var again = await DocentClient.OpenAsync($"Store=postgres;Schema={schema};{place};{Store.Deterministic}");
            Assert.Single((await (await again.Collections.EnsureAsync("notes")).SearchAsync("budget")).Hits);
            Assert.Equal(["1"], await ColumnAsync(inside, $"SELECT count(*)::text FROM {schema}_engine.vectors"));
        }

        foreach (var table in tables) Assert.Equal(["0"], await ColumnAsync(inside, $"SELECT count(*)::text FROM public.\"{table}\""));

        await using var drop = source.CreateCommand($"DROP DATABASE {database} WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ColumnAsync(NpgsqlDataSource source, string sql)
    {
        var values = new List<string>();
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values;
    }
}
