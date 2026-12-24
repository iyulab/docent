using Docent.Core;
using Xunit;

namespace Docent.Tests;

public sealed class ConnectionStringTests
{
    [Theory]
    [InlineData("", "missing_connection_item", "Data Source")]
    [InlineData("Data Source=./x", "missing_connection_item", "Embedding")]
    [InlineData("Data Source=./x;Embedding=magic", "invalid_connection_item", "Embedding")]
    [InlineData("Data Source=./x;Embedding=deterministic;Dimension=8", "unknown_connection_item", "Dimension")]
    [InlineData("Data Source=./x;Embedding=deterministic;Dimensions=many", "invalid_connection_item", "Dimensions")]
    [InlineData("Data Source=./x;Embedding=openai", "missing_connection_item", "Embedding Endpoint")]
    [InlineData("Data Source=./x;Embedding=openai;Embedding Endpoint=nowhere", "invalid_connection_item", "Embedding Endpoint")]
    [InlineData("Data Source=./x;Embedding=openai;Embedding Endpoint=http://h/v1", "missing_connection_item", "Model")]
    [InlineData("Data Source=./x;Embedding=openai;Embedding Endpoint=http://h/v1;Model=m", "missing_connection_item", "Dimensions")]
    [InlineData("Data Source=./x;Embedding=deterministic;Query Prefix=q", "invalid_connection_item", "Query Prefix")]
    [InlineData("Data Source=./x;Embedding=local;Model=./m;Passage Prefix=p", "invalid_connection_item", "Passage Prefix")]
    [InlineData("Data Source=./x;Embedding=local;Model=./m", "invalid_connection_item", "Embedding")]
    [InlineData("Store=oracle", "invalid_connection_item", "Store")]
    [InlineData("Store=postgres;Embedding=deterministic", "missing_connection_item", "Host")]
    [InlineData("Store=postgres;Host=h;Data Source=./x", "invalid_connection_item", "Data Source")]
    [InlineData("Store=postgres;Host=h;Schema=Bad-Name", "invalid_connection_item", "Schema")]
    [InlineData("Store=postgres;Host=h;Port=seven", "invalid_connection_item", "Port")]
    [InlineData("Store=postgres;Host=h;Colour=red", "unknown_connection_item", "Colour")]
    [InlineData("Endpoint=http://h", "missing_connection_item", "Key")]
    [InlineData("Endpoint=nowhere;Key=k", "invalid_connection_item", "Endpoint")]
    [InlineData("Endpoint=http://h;Key=k;Model=m", "invalid_connection_item", "Model")]
    public async Task A_wrong_item_is_refused_by_name_when_opening(string connection, string rule, string item)
    {
        var refusal = await Assert.ThrowsAsync<DocentException>(() => DocentClient.OpenAsync(connection));

        Assert.Equal(rule, refusal.Rule);
        Assert.Equal(item, refusal.Subject);
        Assert.False(Directory.Exists("./x"));
    }

    [Theory]
    [InlineData("Data Source='./x;Embedding Key=sk-secret")]
    [InlineData("Data Source=./x;Embeding Key=sk-secret")]
    [InlineData("Data Source=./x;Embedding=sk-secret")]
    [InlineData("Store=postgres;Host=127.0.0.1;Port=1;Timeout=1;Password=sk-secret;Embedding=deterministic")]
    [InlineData("Store=postgres;Host=127.0.0.1;Port=sk-secret;Embedding=deterministic")]
    [InlineData("Endpoint=sk-secret;Key=sk-secret")]
    public async Task A_refusal_never_repeats_a_value_that_may_be_secret(string connection)
    {
        var refusal = await Assert.ThrowsAsync<DocentException>(() => DocentClient.OpenAsync(connection));

        Assert.DoesNotContain("sk-secret", refusal.ToString());
    }

    [Fact]
    public async Task A_store_that_does_not_answer_is_unavailable()
    {
        var refusal = await Assert.ThrowsAsync<DocentException>(() => DocentClient.OpenAsync("Store=postgres;Host=127.0.0.1;Port=1;Timeout=1;Embedding=deterministic"));

        Assert.Equal((DocentErrorKind.Unavailable, "store_unavailable"), (refusal.Kind, refusal.Rule));
    }

    [Fact]
    public void The_core_knows_no_store_engine_or_protocol()
    {
        // Compiled references do not say which namespace uses them, so the source is read.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Docent.slnx"))) root = root.Parent!;
        var usings = Directory.GetFiles(Path.Combine(root.FullName, "src", "Docent", "Core"), "*.cs")
            .SelectMany(File.ReadAllLines);

        Assert.DoesNotContain(usings, line => new[] { "Npgsql", "Sqlite", "FluxIndex", "System.Net", "System.Data", "Docent.Storage", "Docent.Engine" }.Any(line.Contains));
    }

    [Fact]
    public void The_public_surface_has_no_place_to_plug_implementations_in()
    {
        var types = typeof(DocentClient).Assembly.GetExportedTypes();
        Assert.Empty(typeof(LocalInstance).Assembly.GetExportedTypes().Concat(typeof(Docent.Readers.FileReaders).Assembly.GetExportedTypes()));

        Assert.DoesNotContain(types, t => t.IsInterface || t is { IsAbstract: true, IsSealed: false });
        Assert.All(types.Where(t => t.Namespace != "Docent"), t => Assert.Fail(t.FullName!));
    }
}
