using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteIntakeTests : IntakeTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresIntakeTests(PostgresServer server) : IntakeTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class SqliteRecoveryTests : RecoveryTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresRecoveryTests(PostgresServer server) : RecoveryTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

/// <summary>A server that runs as a process of its own, so that it can be killed, and a model that can be made slow or broken.</summary>
public abstract class ServerProcessTests : IAsyncLifetime
{
    private protected readonly MockEmbeddingServer _model = MockEmbeddingServer.Start();
    private protected ServerProcess _server = null!;

    private protected abstract Store Store { get; }

    public async ValueTask InitializeAsync() => _server = await StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await _model.DisposeAsync();
        await Store.DisposeAsync();
    }

    private protected static string Text(JsonElement body, string name) => body.GetProperty(name).GetString()!;

    private protected static string[] States(JsonElement list) => [.. list.GetProperty("documents").EnumerateArray().Select(d => Text(d, "state"))];

    private protected async Task<ServerProcess> StartAsync() => await ServerProcess.StartAsync(
        $"{await Store.PlaceAsync()};Embedding=openai;Embedding Endpoint={_model.Endpoint};Model={MockEmbeddingServer.Model};Dimensions={MockEmbeddingServer.Dimensions}");

    private protected async Task<string> CollectionAsync(string ns)
    {
        var key = await _server.IssueAsync(ns);
        await _server.SendAsync(key, HttpMethod.Put, "/v1/collections/c", "{}");
        return key;
    }
}

/// <summary>What the server promises about the files that wait.</summary>
public abstract class IntakeTests : ServerProcessTests
{
    [Fact]
    public async Task An_accepted_file_can_be_followed_until_it_is_found()
    {
        var key = await CollectionAsync("t1");
        _model.Delay = TimeSpan.FromMilliseconds(300);

        var (status, body) = await _server.PutAsync(key, "a.txt", "오븐 온도는 175도");
        Assert.Equal((HttpStatusCode.Accepted, "a.txt", 0), (status, Text(body, "name"), body.GetProperty("ahead").GetInt32()));
        foreach (var state in new[] { Text(body, "state"), Text(await _server.GetAsync(key, "/documents/a.txt"), "state") }) Assert.Contains(state, new[] { "queued", "reading", "stored" });
        var done = await _server.GetAsync(key, $"/uploads/{Text(body, "upload")}?wait=30");

        Assert.Equal(("added", "searchable"), (Text(done, "outcome"), Text(done, "state")));
        var listed = await _server.GetAsync(key, "/documents");
        Assert.Equal("searchable", Text(listed.GetProperty("documents")[0], "state"));
        Assert.Equal(0, listed.GetProperty("queue").GetProperty("waiting").GetInt32());
    }

    [Fact]
    public async Task The_newest_file_of_a_name_wins_and_a_deleted_one_does_not_come_back()
    {
        var key = await CollectionAsync("t1");
        _model.Delay = TimeSpan.FromMilliseconds(100);
        for (var i = 0; i < 5; i++) await _server.PutAsync(key, "a.txt", $"판 {i}");
        await _server.PutAsync(key, "b.txt", "지울 문서");
        Assert.Equal(HttpStatusCode.NoContent, (await _server.SendAsync(key, HttpMethod.Delete, "/v1/collections/c/documents/b.txt")).Status);
        await _server.SettledAsync(key);

        Assert.Equal("판 4", Text(await _server.GetAsync(key, "/documents/a.txt?include=text"), "text"));
        Assert.Equal(HttpStatusCode.NotFound, (await _server.SendAsync(key, HttpMethod.Get, "/v1/collections/c/documents/b.txt")).Status);
        for (var i = 0; i < 5; i++) await _server.PutAsync(key, $"{i}.txt", "문서");
        Assert.Equal(HttpStatusCode.NoContent, (await _server.SendAsync(key, HttpMethod.Delete, "/v1/collections/c?confirm=c")).Status);
        Assert.Equal(0, (await _server.StatusAsync()).GetProperty("queue").GetProperty("waiting").GetInt32());
    }

    [Fact]
    public async Task Much_of_one_namespace_does_not_hold_up_another_and_the_model_is_asked_no_more_than_allowed()
    {
        var many = await CollectionAsync("t1");
        var one = await CollectionAsync("t2");
        _model.Delay = TimeSpan.FromMilliseconds(60);
        await Task.WhenAll(Enumerable.Range(0, 150).Select(i => _server.PutAsync(many, $"{i}.txt", $"문서 {i}")));

        var (_, body) = await _server.PutAsync(one, "b.txt", "하나뿐인 문서");
        var line = (await _server.SyncAsync(many)).GetProperty("queue");
        await _server.GetAsync(one, $"/uploads/{Text(body, "upload")}?wait=30");

        Assert.True(line.GetProperty("waiting").GetInt32() > 50);
        Assert.True(line.GetProperty("oldest_waiting_seconds").GetInt32() >= 0);
        Assert.True((await _server.SyncAsync(many)).GetProperty("queue").GetProperty("waiting").GetInt32() > 50, "the one file waited for the many");
        Assert.False((await _server.SyncAsync(one)).GetProperty("queue").TryGetProperty("oldest_waiting_seconds", out _));
        await _server.SettledAsync(many);
        Assert.Equal(ServerProcess.MaxModelCalls, _model.MostAtOnce);
    }
}

/// <summary>What becomes of accepted files when the server or the model stops, and what stays of them.</summary>
public abstract class RecoveryTests : ServerProcessTests
{
    [Fact]
    public async Task A_server_that_is_killed_goes_on_where_it_was()
    {
        const int files = 40;
        var key = await CollectionAsync("t1");
        _model.Delay = TimeSpan.FromMilliseconds(100);
        await _server.PutAsync(key, "locked.pdf", await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Unreadable, "contract.pdf")));
        for (var i = 0; i < files; i++) await _server.PutAsync(key, $"{i:00}.txt", $"문서 번호 {i}");
        while (States(await _server.GetAsync(key, "/documents")).Count(s => s == "searchable") < 3) await Task.Delay(20);

        _server.Kill();
        await _server.DisposeAsync();
        _server = await StartAsync();
        await _server.SettledAsync(key);

        var states = States(await _server.GetAsync(key, "/documents"));
        Assert.Equal((files, 1), (states.Count(s => s == "searchable"), states.Count(s => s == "not_readable")));
        Assert.InRange((await _server.StatusAsync()).GetProperty("files_read_since_start").GetInt32(), 1, files - 3);
        var found = await _server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"문서 번호 27","top":1}""");
        Assert.Equal("27.txt", Text(JsonDocument.Parse(found.Body).RootElement.GetProperty("passages")[0].GetProperty("document"), "name"));
    }

    [Fact]
    public async Task A_file_the_model_cannot_take_yet_is_stored_and_comes_after_by_itself()
    {
        var key = await CollectionAsync("t1");
        _model.Trouble = 503;
        var (_, body) = await _server.PutAsync(key, "a.txt", "오븐 온도");
        var done = await _server.GetAsync(key, $"/uploads/{Text(body, "upload")}?wait=30");
        Assert.Equal("stored", Text(done, "state"));
        Assert.Contains("HTTP 503", Text(done, "problem"));
        Assert.Equal(1, (await _server.SyncAsync(key)).GetProperty("lagging_documents").GetInt32());

        _model.Trouble = null;
        for (var i = 0; i < 300 && Text(await _server.GetAsync(key, "/documents/a.txt"), "state") != "searchable"; i++) await Task.Delay(100);

        Assert.Equal("searchable", Text(await _server.GetAsync(key, "/documents/a.txt"), "state"));
        Assert.Equal(1, (await _server.StatusAsync()).GetProperty("files_read_since_start").GetInt32());
    }

    [Fact]
    public async Task Nothing_of_a_file_stays_once_its_text_is_stored()
    {
        // Not text, so nothing of it is kept as such; larger than a page, so it does not hide in one.
        var marker = "file-marker-" + Guid.NewGuid().ToString("N");
        var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(marker, 5000)));
        var key = await CollectionAsync("t1");
        await _server.PutAsync(key, "a.zip", content);
        await _server.SettledAsync(key);

        for (var i = 0; ; i++)
        {
            if (!(await Store.DumpAsync()).Contains(marker, StringComparison.Ordinal)) break;
            Assert.True(i < 120, "the file is still there");
            await Task.Delay(100);
        }
    }
}

/// <summary>A server in a process of its own.</summary>
internal sealed class ServerProcess : IAsyncDisposable
{
    public const int MaxModelCalls = 3;
    private const string OperatorKey = "operator-key-of-the-tests";
    private readonly Process _process;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private ServerProcess(Process process) => _process = process;

    public static async Task<ServerProcess> StartAsync(string connection)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "Docent.Server.dll")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in new[]
                 {
                     ("DOCENT_CONNECTION", connection), ("DOCENT_OPERATOR_KEY", OperatorKey), ("DOCENT_MAX_MODEL_CALLS", $"{MaxModelCalls}"), ("DOCENT_READERS", "6"), ("ASPNETCORE_URLS", "http://127.0.0.1:0"),
                 }) start.Environment[name] = value;
        var server = new ServerProcess(Process.Start(start)!);
        var line = await server._process.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException(await server._process.StandardError.ReadToEndAsync());
        server._http.BaseAddress = new Uri(line[line.IndexOf("http", StringComparison.Ordinal)..]);
        return server;
    }

    public void Kill() => _process.Kill();

    public async Task<string> IssueAsync(string ns) =>
        JsonDocument.Parse((await SendAsync(OperatorKey, HttpMethod.Post, "/v1/keys", $$"""{"namespace":"{{ns}}","access":"write"}""")).Body).RootElement.GetProperty("key").GetString()!;

    public Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(string key, string name, string text) => PutAsync(key, name, Encoding.UTF8.GetBytes(text));

    public async Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(string key, string name, byte[] content)
    {
        var (status, body) = await SendAsync(key, HttpMethod.Put, "/v1/collections/c/documents/" + name, content);
        return (status, JsonDocument.Parse(body).RootElement);
    }

    public async Task<JsonElement> GetAsync(string key, string path) => JsonDocument.Parse((await SendAsync(key, HttpMethod.Get, "/v1/collections/c" + path)).Body).RootElement;

    public async Task<JsonElement> SyncAsync(string key) => JsonDocument.Parse((await SendAsync(key, HttpMethod.Get, "/v1/sync")).Body).RootElement;

    public async Task<JsonElement> StatusAsync() => JsonDocument.Parse((await SendAsync(OperatorKey, HttpMethod.Get, "/v1/status")).Body).RootElement;

    /// <summary>Waits until no file of the namespace is on its way.</summary>
    public async Task SettledAsync(string key)
    {
        for (var i = 0; i < 600; i++)
        {
            var queue = (await SyncAsync(key)).GetProperty("queue");
            if (queue.GetProperty("waiting").GetInt32() + queue.GetProperty("working").GetInt32() == 0) return;
            await Task.Delay(50);
        }

        Assert.Fail("The files did not come to an end.");
    }

    public Task<(HttpStatusCode Status, string Body)> SendAsync(string key, HttpMethod method, string path, string? body = null) => SendAsync(key, method, path, body is null ? null : Encoding.UTF8.GetBytes(body));

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) _process.Kill();
        await _process.WaitForExitAsync();
        _process.Dispose();
        _http.Dispose();
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string key, HttpMethod method, string path, byte[]? body)
    {
        using var request = new HttpRequestMessage(method, path) { Headers = { Authorization = new("Bearer", key) }, Content = body is null ? null : new ByteArrayContent(body) };
        using var answer = await _http.SendAsync(request);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }
}
