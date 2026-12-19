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
}
