using System.Diagnostics;
using System.Net;
using System.Reflection;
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

    [Fact]
    public async Task A_store_that_is_gone_shows_in_the_health()
    {
        var (_, ready) = await _server.SendAsync("", HttpMethod.Get, "/health");
        await Store.DisposeAsync();
        await Task.Delay(1100);
        var (status, body) = await _server.SendAsync("", HttpMethod.Get, "/health");

        Assert.Equal("""{"status":"ready","store":"answers","model":"answers"}""", ready);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, """{"status":"not_ready","store":"does_not_answer","model":"answers"}"""), (status, body));
        Assert.Equal(HttpStatusCode.OK, (await _server.SendAsync("", HttpMethod.Get, "/health/live")).Status);
    }
}

/// <summary>A server that runs as a process of its own, so that it can be killed, and a model that can be made slow or broken.</summary>
public abstract class ServerProcessTests : IAsyncLifetime
{
    private protected readonly MockModelServer _model = MockModelServer.Start();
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
        $"{await Store.PlaceAsync()};Embedding=openai;Embedding Endpoint={_model.Endpoint};Model={MockModelServer.Model};Dimensions={MockModelServer.Dimensions}");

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
    public async Task The_server_leaves_the_documents_of_a_folder_to_the_client_that_loads_and_counts_them()
    {
        var key = await CollectionAsync("t1");
        var (_, stored) = await _server.SendAsync(key, HttpMethod.Put, "/v1/collections/c/folder/files/a.txt", "오븐 온도는 175도");
        var id = Text(JsonDocument.Parse(stored).RootElement.GetProperty("written"), "id");

        // Longer than the server waits between two looks at what lags.
        await Task.Delay(TimeSpan.FromSeconds(7));
        var (_, loaded) = await _server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/folder/load", $$"""{"ids":["{{id}}"]}""");

        Assert.Equal(1, JsonDocument.Parse(loaded).RootElement.GetProperty("embedded").GetInt32());

        // A client that has finished holds nothing back, whatever it left behind.
        await _server.SendAsync(key, HttpMethod.Put, "/v1/collections/c/folder/files/b.txt", "금형 온도는 180도");
        await _server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/folder/finish", """{"run":0}""");
        for (var i = 0; i < 100 && Text(await _server.GetAsync(key, "/documents/b.txt"), "state") != "searchable"; i++) await Task.Delay(100);
        Assert.Equal("searchable", Text(await _server.GetAsync(key, "/documents/b.txt"), "state"));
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

        // Slow enough that the calls overlap on any machine: all that are allowed are used, and never one more.
        _model.Delay = TimeSpan.FromSeconds(1);
        for (var i = 0; i < 300 && _model.MostAtOnce < ServerProcess.MaxModelCalls; i++) await Task.Delay(100);
        await Task.Delay(TimeSpan.FromSeconds(2));
        _model.Delay = TimeSpan.FromMilliseconds(60);
        await _server.SettledAsync(many);
        Assert.Equal(ServerProcess.MaxModelCalls, _model.MostAtOnce);
    }

    [Fact]
    public async Task Long_files_of_several_namespaces_do_not_hold_up_the_short_file_of_another()
    {
        // Two readers more than one namespace may have, so that these would take all of them while the model is slow.
        var busy = new[] { await CollectionAsync("t1"), await CollectionAsync("t2") };
        var one = await CollectionAsync("t3");
        _model.Delay = TimeSpan.FromMilliseconds(1_500); // Long beside what a busy machine needs to read and store the short file, during which the others go on calling.
        var text = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"Line {i} of a long file that takes a while to index.\n\n"));
        foreach (var key in busy)
            for (var i = 0; i < 4; i++) await _server.PutAsync(key, $"{i}.md", text);
        async Task<int> StoredAsync() => (await Task.WhenAll(busy.Select(key => _server.GetAsync(key, "/documents")))).Sum(list => States(list).Count(state => state == "stored"));
        for (var i = 0; i < 600 && await StoredAsync() < 6; i++) await Task.Delay(50);

        var before = _model.Requests;
        var (_, body) = await _server.PutAsync(one, "b.txt", "하나뿐인 문서");
        var done = await _server.GetAsync(one, $"/uploads/{Text(body, "upload")}?wait=30");

        // Each long file takes more than thirty calls. Counted, not timed: a busy machine is slow at everything.
        Assert.Equal("searchable", Text(done, "state"));
        Assert.InRange(_model.Requests - before, 1, 25);
        foreach (var key in busy) await _server.SendAsync(key, HttpMethod.Delete, "/v1/collections/c?confirm=c");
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

        // Slow enough that most still wait when the server goes, however long it takes to send them.
        _model.Delay = TimeSpan.FromMilliseconds(800);
        await _server.PutAsync(key, "locked.pdf", await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Unreadable, "contract.pdf")));
        for (var i = 0; i < files; i++) await _server.PutAsync(key, $"{i:00}.txt", $"문서 번호 {i}");
        while (States(await _server.GetAsync(key, "/documents")).Count(s => s == "searchable") < 3) await Task.Delay(20);

        _server.Kill();
        await _server.DisposeAsync();
        _model.Delay = TimeSpan.FromMilliseconds(20);
        _server = await StartAsync();
        await _server.SettledAsync(key);

        var states = States(await _server.GetAsync(key, "/documents"));
        Assert.Equal((files, 1), (states.Count(s => s == "searchable"), states.Count(s => s == "not_readable")));
        Assert.InRange((await _server.StatusAsync()).GetProperty("files_read_since_start").GetInt32(), 1, files - 3);
        var found = await _server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"문서 번호 27","top":1}""");
        Assert.Equal("27.txt", Text(JsonDocument.Parse(found.Body).RootElement.GetProperty("passages")[0].GetProperty("document"), "name"));
    }

    [Fact]
    public async Task A_good_file_is_not_lost_when_the_server_stops_on_it_again_and_again()
    {
        var key = await CollectionAsync("t1");
        var text = string.Concat(Enumerable.Range(0, 150_000).Select(i => $"Line {i} of a long file that takes a while to read.\n\n"));
        await _server.PutAsync(key, "long.md", text);
        for (var i = 0; i < 2; i++)
        {
            while (Text(await _server.GetAsync(key, "/documents/long.md"), "state") is var state && state != "reading") Assert.Equal("queued", state);
            _server.Kill();
            await _server.DisposeAsync();
            _server = await StartAsync();
        }

        while (Text(await _server.GetAsync(key, "/documents/long.md"), "state") is "queued" or "reading") await Task.Delay(50);
        var document = await _server.GetAsync(key, "/documents/long.md");
        Assert.False(document.TryGetProperty("reason", out _), document.GetRawText());
        Assert.True(document.GetProperty("passages").GetInt32() > 1000);
    }

    [Fact]
    public async Task A_document_is_deleted_while_the_model_still_works_on_it()
    {
        var key = await CollectionAsync("t1");
        _model.Delay = TimeSpan.FromSeconds(1);
        await _server.PutAsync(key, "long.md", string.Concat(Enumerable.Range(0, 20_000).Select(i => $"Line {i} of a long file that takes a while to index.\n\n")));
        while (Text(await _server.GetAsync(key, "/documents/long.md"), "state") != "stored" || _model.Requests == 0) await Task.Delay(20);

        var (status, body) = await _server.SendAsync(key, HttpMethod.Delete, "/v1/collections/c/documents/long.md");
        Assert.True(status == HttpStatusCode.NoContent, body);
        Assert.Equal(HttpStatusCode.NotFound, (await _server.SendAsync(key, HttpMethod.Get, "/v1/collections/c/documents/long.md")).Status);
        await _server.SettledAsync(key);

        // The whole file takes more than thirty calls. Counted, not timed: a busy machine is slow at everything.
        Assert.InRange(_model.Requests, 1, 15);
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

public sealed class SqliteQuietTests : QuietTests
{
    private protected override Store Store { get; } = new SqliteStore();

    [Fact]
    public async Task A_store_that_can_be_read_and_not_written_shows_in_the_health()
    {
        var place = await Store.PlaceAsync();
        await using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(place[(place.LastIndexOf('=') + 1)..], "records.db")};Pooling=False");
        await other.OpenAsync();
        async Task RunAsync(string sql)
        {
            await using var command = other.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        async Task<string> HealthAsync(HttpStatusCode awaited)
        {
            for (var i = 0; ; i++)
            {
                var (status, body) = await _server.SendAsync("", HttpMethod.Get, "/health");
                if (status == awaited || i == 60) return $"{(int)status} {body}";
                await Task.Delay(500);
            }
        }

        Assert.StartsWith("200 ", await HealthAsync(HttpStatusCode.OK));

        // Somebody who writes much only makes it take longer.
        await RunAsync("BEGIN IMMEDIATE");
        await Task.Delay(TimeSpan.FromSeconds(11));
        var (whileBusy, _) = await _server.SendAsync("", HttpMethod.Get, "/health");
        await RunAsync("ROLLBACK");
        Assert.Equal(HttpStatusCode.OK, whileBusy);

        await RunAsync("CREATE TRIGGER full BEFORE INSERT ON server_written BEGIN SELECT RAISE(ABORT, 'full'); END");
        Assert.Equal("""503 {"status":"not_ready","store":"cannot_write","model":"answers"}""", await HealthAsync(HttpStatusCode.ServiceUnavailable));
        await RunAsync("DROP TRIGGER full");
        Assert.StartsWith("200 ", await HealthAsync(HttpStatusCode.OK));
        for (var i = 0; i < 100 && !_server.Log.Contains("store cannot_write · model answers: The sqlite store", StringComparison.Ordinal); i++) await Task.Delay(100);
        Assert.Contains("store cannot_write · model answers: The sqlite store", _server.Log);
    }
}

public sealed class PostgresQuietTests(PostgresServer server) : QuietTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

/// <summary>What the server tells those who run it.</summary>
public abstract class QuietTests : ServerProcessTests
{
    [Fact]
    public async Task The_log_holds_names_and_numbers_and_never_a_text_a_question_or_a_key()
    {
        const string body = "BODYMARK", question = "QUESTIONMARK", wrong = "dk_KEYMARK";
        var key = await CollectionAsync("t1");
        async Task Send(string method, string path, string? content = null, string? by = null) => await _server.SendAsync(by ?? key, new HttpMethod(method), path, content);
        var search = $$"""{"query":"{{question}}","where":{"{{question}}":"x"} }""";

        await _server.SettledAsync(key);
        await Send("PUT", "/v1/collections/c/documents/oven%20manual.txt?wait=30", body);
        await Send("PUT", "/v1/collections/c/documents/line.pdf?wait=30", body);
        await Send("POST", "/v1/collections/c/records", $$"""{"records":[{"id":"r","text":"{{body}}"},{"id":"r","text":"{{body}}"}]}""");
        await Send("POST", "/v1/collections/c/records", body);
        await Send("POST", "/v1/collections/c/documents/search", search);
        await Send("POST", "/v1/collections/c/documents/search", $$"""{"query":"{{question}}"}""");
        await Send("GET", $"/v1/collections/c/documents/search?query={question}");
        await Send("GET", $"/{question}?key={wrong}");
        await Send("GET", "/v1/collections", by: wrong);
        await Send("POST", "/mcp", $$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{question}}","arguments":{"query":"{{question}}"} } }""");
        await Send("GET", "/health");
        await Send("GET", "/health/live");
        _model.Trouble = 500;
        await Send("PUT", "/v1/collections/c/documents/late.txt?wait=30", body);
        await Send("POST", "/v1/collections/c/documents/search", $$"""{"query":"{{question}}"}""");
        for (var i = 0; i < 100 && !_server.Log.Contains("· embedding_unavailable: ", StringComparison.Ordinal); i++) await Task.Delay(100); // The line follows the answer.
        _server.Kill();
        await _server.DisposeAsync();

        var log = _server.Log;
        Assert.All(new[] { body, question, "KEYMARK", key, key[3..], "health", "operator-key" }, mark => Assert.DoesNotContain(mark, log, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("PUT /v1/collections/{collection}/documents/{**name} 200 in ", log);
        Assert.Contains("· namespace \"t1\" · collection \"c\" · document \"oven manual.txt\"", log);
        Assert.Contains("file \"oven manual.txt\" searchable after ", log);
        Assert.Contains("file \"line.pdf\" not_readable (damaged) after ", log);
        Assert.Contains("file \"late.txt\" stored, not searchable yet (The embedding server answered HTTP 500", log);
        Assert.Contains("(unknown address) 404", log);
        Assert.Contains("· invalid_key", log);
        Assert.Contains("· embedding_unavailable: The embedding server answered HTTP 500", log);
    }

    [Fact]
    public async Task The_health_tells_a_model_that_is_away_from_one_that_answers()
    {
        var key = await CollectionAsync("t1");
        Assert.Equal((HttpStatusCode.OK, """{"status":"ready","store":"answers","model":"answers"}"""), await _server.SendAsync("", HttpMethod.Get, "/health"));
        var asked = _model.Requests;
        for (var i = 0; i < 20; i++) await _server.SendAsync("", HttpMethod.Get, "/health");
        Assert.InRange(_model.Requests - asked, 0, 1);

        _model.Trouble = 503;
        await _server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"오븐"}""");
        await Task.Delay(1100);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, """{"status":"not_ready","store":"answers","model":"does_not_answer"}"""), await _server.SendAsync("", HttpMethod.Get, "/health"));
        Assert.Contains("HTTP 503", Text(await _server.StatusAsync(), "model_trouble"));

        _model.Trouble = null;
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.OK, (await _server.SendAsync("", HttpMethod.Get, "/health")).Status);
    }
}

/// <summary>Reading a file apart from the server.</summary>
public sealed class ReadingApartTests
{
    [Fact]
    public async Task It_reads_what_the_server_reads_and_ends_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var content = await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Readable, "공정", "oven-manual.pdf"), ct);
        var here = Docent.Core.Satellite.Find<Docent.Core.IFileReading>("Docent.Files")!.Read("a \"b\".pdf", content);
        var apart = await new Docent.Server.ReadingApart(ServerProcess.Server).ReadAsync("a \"b\".pdf", content, ct);
        Assert.Equal((here.Text, here.Reason, here.Detail), (apart.Text, apart.Reason, apart.Detail));
        Assert.Equal(here.Blocks, apart.Blocks);

        var ended = await new Docent.Server.ReadingApart(ServerProcess.Server, memory: 32 << 20).ReadAsync("a.md", new byte[64 << 20], ct);
        Assert.Equal("damaged", ended.Reason);
    }
}

/// <summary>A server in a process of its own.</summary>
internal sealed class ServerProcess : IAsyncDisposable
{
    public const int MaxModelCalls = 3;
    private const string OperatorKey = "operator-key-of-the-tests";
    internal static readonly string Server = typeof(ServerProcess).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "Server").Value!;
    private readonly Process _process;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log = new();
    private Task _reading = Task.CompletedTask;
    private bool _isDisposed;
    // A system may take only 128 new connections at a time.
    private readonly HttpClient _http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 64 }) { Timeout = TimeSpan.FromSeconds(60) };

    private ServerProcess(Process process) => _process = process;

    public static async Task<ServerProcess> StartAsync(string connection)
    {
        var start = new ProcessStartInfo("dotnet", [Server]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in new[]
                 {
                     ("DOCENT_CONNECTION", connection), ("DOCENT_OPERATOR_KEY", OperatorKey), ("DOCENT_MAX_MODEL_CALLS", $"{MaxModelCalls}"), ("DOCENT_READERS", "6"), ("ASPNETCORE_URLS", "http://127.0.0.1:0"),
                 }) start.Environment[name] = value;
        var server = new ServerProcess(Process.Start(start)!);
        var line = "";
        while (!line.Contains("listens at", StringComparison.Ordinal))
        {
            line = await server._process.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException(await server._process.StandardError.ReadToEndAsync());
            server._log.Enqueue(line);
        }

        // Read on, also so that the server never waits for somebody to take its lines.
        server._reading = Task.WhenAll(server.ReadOnAsync(server._process.StandardOutput), server.ReadOnAsync(server._process.StandardError));
        server._http.BaseAddress = new Uri(line[line.IndexOf("http", StringComparison.Ordinal)..]);
        return server;
    }

    /// <summary>Everything the server has written so far.</summary>
    public string Log => string.Join('\n', _log);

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
        if (_isDisposed) return;
        _isDisposed = true;
        if (!_process.HasExited) _process.Kill();
        await _process.WaitForExitAsync();
        await _reading;
        _process.Dispose();
        _http.Dispose();
    }

    private async Task ReadOnAsync(StreamReader lines)
    {
        while (await lines.ReadLineAsync() is { } line) _log.Enqueue(line);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string key, HttpMethod method, string path, byte[]? body)
    {
        using var request = new HttpRequestMessage(method, path) { Headers = { Authorization = new("Bearer", key) }, Content = body is null ? null : new ByteArrayContent(body) };
        using var answer = await _http.SendAsync(request);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }
}
