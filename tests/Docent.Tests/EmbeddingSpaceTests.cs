using Docent.Core;
using Docent.Embeddings;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteEmbeddingSpaceTests : EmbeddingSpaceTests
{
    protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresEmbeddingSpaceTests(PostgresServer server) : EmbeddingSpaceTests
{
    protected override Store Store { get; } = new PostgresStore(server);
}

/// <summary>A local model is known by its files: its folder may be renamed, and its weights may not be swapped.</summary>
public abstract class EmbeddingSpaceTests : IAsyncLifetime
{
    protected abstract Store Store { get; }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => Store.DisposeAsync();

    [Fact]
    public async Task A_model_whose_folder_was_renamed_still_finds_by_vector()
    {
        await using (var created = await OpenAsync("e5", "weights-1"))
            await created.PutAsync(await CollectionAsync(created), [new DocentRecord("a", "보증금은 계약 종료일에 돌려준다.")], default);

        await using var renamed = await OpenAsync("e5-moved", "weights-1");
        var result = await renamed.SearchAsync(await CollectionAsync(renamed), new SearchRequest("deposit"), default);

        Assert.Equal("a", Assert.Single(result.Hits).Id);
        await renamed.PutAsync(await CollectionAsync(renamed), [new DocentRecord("b", "점심은 구내식당에서 먹었다.")], default);
        Assert.Equal(2, (await renamed.SearchAsync(await CollectionAsync(renamed), new SearchRequest("deposit"), default)).Hits.Count);
    }

    [Fact]
    public async Task Other_weights_under_the_same_name_are_refused()
    {
        await (await OpenAsync("e5", "weights-1")).DisposeAsync();

        Assert.Equal("embedding_space_mismatch", (await Assert.ThrowsAsync<DocentException>(() => OpenAsync("e5", "weights-2"))).Rule);
    }

    private static async Task<CollectionRow> CollectionAsync(RecordCore core) => (await core.EnsureAsync("default", "c", null, [], default)).Row;

    private async Task<RecordCore> OpenAsync(string name, string revision) => await InstanceOpener.OpenAsync(
        ConnectionInfo.Parse($"{await Store.PlaceAsync()};{Store.Deterministic}"),
        (_, _) => Task.FromResult<IEmbedder>(new NamedEmbedder(new EmbeddingSpace("local", name, 16, revision))), default);

    /// <summary>Stands in for a local model, whose name is its folder's.</summary>
    private sealed class NamedEmbedder(EmbeddingSpace space) : IEmbedder
    {
        private readonly DeterministicEmbedder _vectors = new(space.Dimensions);

        public EmbeddingSpace Space => space;

        public Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct) => _vectors.EmbedRecordsAsync(texts, ct);

        public Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) => _vectors.EmbedQueryAsync(query, ct);

        public ValueTask DisposeAsync() => _vectors.DisposeAsync();
    }
}

public sealed class ModelFilesTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "docent-tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task The_fingerprint_follows_the_weights_and_nothing_else()
    {
        var one = await FingerprintAsync("one", "model.onnx", ("model.onnx", "w1"), ("model.onnx_data", "d1"), ("config.json", "x"));

        Assert.Equal(one, await FingerprintAsync("same", "model.onnx", ("model.onnx", "w1"), ("model.onnx_data", "d1"), ("config.json", "y")));
        Assert.NotEqual(one, await FingerprintAsync("graph", "model.onnx", ("model.onnx", "w2"), ("model.onnx_data", "d1")));
        Assert.NotEqual(one, await FingerprintAsync("data", "model.onnx", ("model.onnx", "w1"), ("model.onnx_data", "d2")));
    }

    private async Task<string> FingerprintAsync(string folder, string model, params (string Name, string Text)[] files)
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, folder)).FullName;
        foreach (var (name, text) in files) await File.WriteAllTextAsync(Path.Combine(path, name), text);
        return await ModelFiles.FingerprintAsync(Path.Combine(path, model), default);
    }
}
