using Docent.Core;
using Docent.Engine;
using Docent.Storage;
using Npgsql;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteSearchIndex : SearchIndexTests
{
    private readonly SqliteStore _store = new();

    private protected override async Task<SqlDialect> DialectAsync()
    {
        var dialect = new SqliteDialect(_store.Folder);
        await dialect.PrepareAsync(default);
        return dialect;
    }

    public override ValueTask DisposeAsync() => _store.DisposeAsync();
}

public sealed class PostgresSearchIndex(PostgresServer server) : SearchIndexTests
{
    private readonly PostgresStore _store = new(server);

    private protected override async Task SettleAsync()
    {
        await using var source = NpgsqlDataSource.Create(await server.ConnectionStringAsync());
        await using var analyze = source.CreateCommand("ANALYZE");
        await analyze.ExecuteNonQueryAsync();
    }

    private protected override async Task<SqlDialect> DialectAsync()
    {
        var connection = ConnectionInfo.Parse(await _store.PlaceAsync());
        return new PostgresDialect(connection.DriverItems, connection.SchemaName);
    }

    public override ValueTask DisposeAsync() => _store.DisposeAsync();
}

/// <summary>What docent relies on the engine for: both legs, over items of several parts.</summary>
public abstract class SearchIndexTests : IAsyncDisposable
{
    private static readonly float[] Vector = [1, 0, 0, 0];

    private protected abstract Task<SqlDialect> DialectAsync();

    /// <summary>Lets the store see what it holds, as it would by itself in time: a planner without statistics may skip the vector index.</summary>
    private protected virtual Task SettleAsync() => Task.CompletedTask;

    public abstract ValueTask DisposeAsync();

    [Fact]
    public async Task Both_legs_find_every_part_by_its_own_id()
    {
        await using var index = await OpenAsync();
        await index.ReplaceAsync([Entry("a", 5)], default);

        var legs = await SearchAsync(index);

        string[] parts = ["a/0", "a/1", "a/2", "a/3", "a/4"];
        Assert.Equal(parts, legs.Vector.Select(c => c.Id).Order());
        Assert.Equal(parts, legs.Keyword.Select(c => c.Id).Order());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task Fewer_parts_leave_none_of_the_old_ones(int count)
    {
        await using var index = await OpenAsync();
        await index.ReplaceAsync([Entry("a", 5), Entry("b", 1)], default);
        await index.ReplaceAsync([Entry("a", count)], default);

        var legs = await SearchAsync(index);

        var parts = Enumerable.Range(0, count).Select(i => $"a/{i}").Append("b/0").ToArray();
        Assert.Equal(parts, legs.Vector.Select(c => c.Id).Order());
        Assert.Equal(parts, legs.Keyword.Select(c => c.Id).Order());
    }

    [Fact]
    public async Task Deleting_and_purging_take_every_part()
    {
        await using var index = await OpenAsync();
        await index.ReplaceAsync([Entry("a", 3), Entry("b", 3)], default);

        await index.DeleteAsync(new ItemKey(ItemKind.Record, "c", "a"), default);
        var legs = await SearchAsync(index);
        Assert.All(legs.Vector.Concat(legs.Keyword), c => Assert.StartsWith("b/", c.Id));
        Assert.Equal(6, legs.Vector.Count + legs.Keyword.Count);

        await index.PurgeAsync("c", default);
        legs = await SearchAsync(index);
        Assert.Empty(legs.Vector.Concat(legs.Keyword));
    }

    /// <summary>An approximate index may miss a few, but not one in ten of the nearest.</summary>
    [Fact]
    public async Task The_vector_leg_finds_nearly_all_of_the_nearest_among_many()
    {
        const int items = 3000, dimensions = 64, asked = 50, questions = 20;
        var random = new Random(1);
        float[] Unit()
        {
            var v = Enumerable.Range(0, dimensions).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
            var length = MathF.Sqrt(v.Sum(x => x * x));
            return [.. v.Select(x => x / length)];
        }

        var vectors = Enumerable.Range(0, items).Select(_ => Unit()).ToArray();
        await using var index = await OpenAsync(dimensions);
        await index.ReplaceAsync([.. vectors.Index().Chunk(100).Select(parts => new IndexEntry(new ItemKey(ItemKind.Record, "c", $"{parts[0].Index}"),
            [.. parts.Select(p => (new ItemPart($"{p.Index}", "온도"), p.Item))], new Dictionary<string, string[]>()))], default);
        await SettleAsync();

        var found = 0;
        for (var i = 0; i < questions; i++)
        {
            var question = Unit();
            var legs = await index.SearchAsync(ItemKind.Record, "c", "온도", question, null, null, asked, default);
            var nearest = vectors.Index().OrderByDescending(v => v.Item.Zip(question, (a, b) => a * b).Sum()).Take(asked).Select(v => $"{v.Index}");
            found += nearest.Intersect(legs.Vector.Select(c => c.Id)).Count();
            Assert.Equal(legs.Vector.OrderByDescending(c => c.Score).Select(c => c.Score), legs.Vector.Select(c => c.Score));
        }

        Assert.True(found >= 0.92 * questions * asked, $"{found} of {questions * asked}");
    }

    private async Task<FluxIndexSearch> OpenAsync(int dimensions = 4)
    {
        var index = new FluxIndexSearch(await DialectAsync(), new EmbeddingSpace("test", "test", dimensions, "1"));
        await index.ProvisionAsync(default);
        return index;
    }

    private static Task<Legs> SearchAsync(FluxIndexSearch index) => index.SearchAsync(ItemKind.Record, "c", "온도", Vector, null, null, 50, default);

    private static IndexEntry Entry(string id, int parts) => new(new ItemKey(ItemKind.Record, "c", id),
        [.. Enumerable.Range(0, parts).Select(i => (new ItemPart($"{id}/{i}", $"{i}번째 온도 기록"), Vector))], new Dictionary<string, string[]>());
}
