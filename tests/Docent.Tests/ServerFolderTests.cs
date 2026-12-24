using System.Net;
using System.Text;
using System.Text.Json;
using Docent.Server;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteServerFolderTests : ServerFolderTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresServerFolderTests(PostgresServer server) : ServerFolderTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

/// <summary>Collections that follow a folder the server can see.</summary>
public abstract class ServerFolderTests : IAsyncLifetime
{
    private const string Sync = "/v1/collections/c/folder/sync?wait=60";
    private readonly string _above = Directory.CreateTempSubdirectory("docent-folders-").FullName;
    private readonly HttpClient _http = new();
    private DocentServer _server = null!;
    private string _key = "";

    private protected abstract Store Store { get; }

    private string Manuals => Path.Combine(_above, "root", "t1", "manuals");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Manuals);
        Directory.CreateDirectory(Path.Combine(_above, "root", "t2", "plans"));
        File.WriteAllText(Path.Combine(_above, "root", "t2", "plans", "secret.txt"), "비밀 계획");
        File.WriteAllText(Path.Combine(_above, "outside.txt"), "바깥 글");
        _server = await DocentServer.StartAsync(new ServerSettings
        {
            Connection = $"{await Store.PlaceAsync()};{Store.Deterministic}", OperatorKey = RemoteStore.OperatorKey, Folders = Path.Combine(_above, "root"),
        }, "http://127.0.0.1:0", TestContext.Current.CancellationToken);
        _key = await RemoteStore.IssueAsync(_server, "t1", "write");
        await SendAsync(HttpMethod.Put, "/v1/collections/c", "{}");
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        await Store.DisposeAsync();
        Directory.Delete(_above, recursive: true);
    }

    [Fact]
    public async Task A_collection_follows_a_folder_and_says_how_far()
    {
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) Write(name, $"오븐 온도 {name}");
        var (_, preview) = await SendAsync(HttpMethod.Post, "/v1/collections/c/folder/sync", """{"folder":"manuals","preview":true}""");
        Assert.Equal(3, preview.GetProperty("added").GetInt32());
        Assert.Equal((0, 0, 0, 0), Counts((await SendAsync(HttpMethod.Get, "/v1/collections/c/folder")).Body));

        var (status, first) = await SendAsync(HttpMethod.Post, Sync, """{"folder":"manuals"}""");
        Assert.Equal((HttpStatusCode.OK, "finished", (3, 0, 0, 0)), (status, first.GetProperty("run").GetProperty("state").GetString(), Counts(first)));
        Assert.Equal((0, 0, 0, 3), Counts((await SendAsync(HttpMethod.Post, Sync, """{"folder":"manuals"}""")).Body));

        Write("a.txt", "이제는 냉각 온도");
        File.Delete(Path.Combine(Manuals, "b.txt"));
        Write("sub/d.txt", "새 글");
        var before = Listing();
        var (_, third) = await SendAsync(HttpMethod.Post, Sync, """{"folder":"manuals"}""");
        Assert.Equal((1, 1, 1, 1), Counts(third));
        Assert.Equal(before, Listing());

        var folder = (await SendAsync(HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"냉각"}""")).Body.GetProperty("explanation").GetProperty("folder");
        Assert.Equal(("manuals", false), (folder.GetProperty("folder").GetString(), folder.GetProperty("is_unfinished").GetBoolean()));
        Assert.True(folder.GetProperty("finished_at").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.DoesNotContain(_above, third.GetRawText());
    }

    [Fact]
    public async Task A_folder_that_looks_empty_or_is_another_one_removes_nothing()
    {
        Write("a.txt", "오븐 온도");
        await SendAsync(HttpMethod.Post, Sync, """{"folder":"manuals"}""");
        Directory.CreateDirectory(Path.Combine(_above, "root", "t1", "other"));
        File.Move(Path.Combine(Manuals, "a.txt"), Path.Combine(_above, "root", "t1", "other", "b.txt"));

        await RefusedAsync(HttpStatusCode.Conflict, "folder_empty", "manuals", "'folder_emptied': true");
        await RefusedAsync(HttpStatusCode.Conflict, "other_folder", "other", "'folder_moved': true");
        Directory.Delete(Manuals);
        await RefusedAsync(HttpStatusCode.BadRequest, "folder_not_found", "manuals");
        Assert.Equal(1, (await SendAsync(HttpMethod.Get, "/v1/collections/c/folder")).Body.GetProperty("documents").GetProperty("documents").GetInt32());
        Assert.Equal((0, 0, 0, 0, 1), Moved((await SendAsync(HttpMethod.Post, Sync, """{"folder":"other","folder_moved":true}""")).Body));

        static (int, int, int, int, int) Moved(JsonElement body)
        {
            var (added, changed, removed, unchanged) = Counts(body);
            return (added, changed, removed, unchanged, body.GetProperty("run").GetProperty("renamed").GetInt32());
        }
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../t2/plans")]
    [InlineData("manuals/../../t2/plans")]
    [InlineData("/etc")]
    [InlineData("")]
    [InlineData("a\\b")]
    [InlineData("escape")]
    [InlineData("chain/plans")]
    public async Task Nothing_outside_the_namespaces_folder_can_be_named(string folder)
    {
        var own = Path.Combine(_above, "root", "t1");
        Directory.CreateSymbolicLink(Path.Combine(own, "escape"), Path.Combine(_above, "root", "t2", "plans"));
        Directory.CreateSymbolicLink(Path.Combine(own, "chain"), Path.Combine("..", "t2"));

        await RefusedAsync(HttpStatusCode.BadRequest, "folder_outside", folder);
    }

    [Fact]
    public async Task Links_inside_a_folder_do_not_lead_out_of_it_and_are_named()
    {
        Write("a.txt", "오븐 온도");
        File.CreateSymbolicLink(Path.Combine(Manuals, "in.txt"), Path.Combine(Manuals, "a.txt"));
        File.CreateSymbolicLink(Path.Combine(Manuals, "out.txt"), Path.Combine(_above, "outside.txt"));
        Directory.CreateSymbolicLink(Path.Combine(Manuals, "plans"), Path.Combine(_above, "root", "t2", "plans"));

        // The path of this one stays inside, and only a part on its way leads out.
        Directory.CreateSymbolicLink(Path.Combine(Manuals, "hop"), Path.Combine(_above, "root", "t2"));
        File.CreateSymbolicLink(Path.Combine(Manuals, "far.txt"), Path.Combine(Manuals, "hop", "plans", "secret.txt"));

        await SendAsync(HttpMethod.Post, Sync, """{"folder":"manuals"}""");

        var documents = (await SendAsync(HttpMethod.Get, "/v1/collections/c/documents")).Body.GetProperty("documents").EnumerateArray().ToDictionary(d => d.GetProperty("name").GetString()!, d => d.GetProperty("state").GetString());
        Assert.Equal(["a.txt searchable", "far.txt not_readable", "hop/ not_readable", "in.txt searchable", "out.txt not_readable", "plans/ not_readable"], documents.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => $"{d.Key} {d.Value}"));
        var dump = await Store.DumpAsync();
        Assert.DoesNotContain("비밀 계획", dump);
        Assert.DoesNotContain("바깥 글", dump);
    }

    [Fact]
    public async Task A_namespace_without_a_folder_and_a_read_key_get_nowhere()
    {
        (_key, var own) = (await RemoteStore.IssueAsync(_server, "t3", "write"), _key);
        await SendAsync(HttpMethod.Put, "/v1/collections/c", "{}");
        await RefusedAsync(HttpStatusCode.BadRequest, "folder_not_found", ".");
        _key = await RemoteStore.IssueAsync(_server, "T1", "write");
        await SendAsync(HttpMethod.Put, "/v1/collections/c", "{}");
        await RefusedAsync(HttpStatusCode.BadRequest, "folder_not_found", "manuals");
        _key = await RemoteStore.IssueAsync(_server, "t1", "read");
        await RefusedAsync(HttpStatusCode.Forbidden, "read_only_key", "manuals");
        _key = own;
        Write("a.txt", "오븐 온도");
        Assert.Equal((1, 0, 0, 0), Counts((await SendAsync(HttpMethod.Post, Sync, """{"folder":"."}""")).Body));
    }

    private static (int Added, int Changed, int Removed, int Unchanged) Counts(JsonElement body)
    {
        if (!body.TryGetProperty("run", out var run)) return (0, 0, 0, 0);
        int Of(string name) => run.GetProperty(name).GetInt32();
        return (Of("added"), Of("changed"), Of("removed"), Of("unchanged"));
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(Manuals, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);

        // Old enough that its time can be trusted.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5).AddSeconds(text.Length));
    }

    private string[] Listing() => [.. Directory.GetFiles(Manuals, "*", SearchOption.AllDirectories).Order().Select(f => $"{f} {File.GetLastWriteTimeUtc(f):O} {File.ReadAllText(f)}")];

    private async Task RefusedAsync(HttpStatusCode status, string rule, string folder, string says = "")
    {
        var (answered, body) = await SendAsync(HttpMethod.Post, Sync, JsonSerializer.Serialize(new { folder }));
        Assert.Equal((status, rule), (answered, body.GetProperty("rule").GetString()));
        Assert.Contains(says, body.GetProperty("message").GetString());
        Assert.DoesNotContain(_above, body.GetRawText());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string? body = null)
    {
        using var request = new HttpRequestMessage(method, _server.Address + path) { Headers = { Authorization = new("Bearer", _key) }, Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };
        using var answer = await _http.SendAsync(request, TestContext.Current.CancellationToken);
        return (answer.StatusCode, JsonDocument.Parse(await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement);
    }
}
