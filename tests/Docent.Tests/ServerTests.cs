using System.Net;
using System.Text;
using System.Text.Json;
using Docent.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteServerTests : ServerTests
{
    private protected override Store Behind { get; } = new SqliteStore();
}

public sealed class PostgresServerTests(PostgresServer server) : ServerTests
{
    private protected override Store Behind { get; } = new PostgresStore(server);
}

/// <summary>What the server promises beyond the API it shares with an instance inside the process: keys, namespaces and plain HTTP.</summary>
public abstract class ServerTests : IAsyncLifetime
{
    private readonly HttpClient _http = new();
    private RemoteStore _store = null!;
    private DocentServer _server = null!;

    private protected abstract Store Behind { get; }

    public async ValueTask InitializeAsync()
    {
        _store = new RemoteStore(Behind);
        _server = await _store.ServerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _store.DisposeAsync();
    }

    [Fact]
    public async Task No_file_is_told_to_be_on_its_way_beside_an_empty_queue()
    {
        var key = await KeyAsync("t1", "write");
        await SendAsync(key, "PUT", "/v1/collections/c", "{}");
        // A long list takes a while to read, which is when the last file can get done.
        await Parallel.ForEachAsync(Enumerable.Range(0, 100), async (i, _) => await SendAsync(key, "PUT", $"/v1/collections/c/documents/before-{i}.txt?wait=60", $"앞 문서 {i}"));
        for (var round = 0; round < 8; round++)
        {
            await SendAsync(key, "PUT", $"/v1/collections/c/documents/{round}.txt", $"문서 {round}");
            // Several ask at once, so that some answer falls into the moment in which the last file is done.
            await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            {
                while (true)
                {
                    var body = JsonDocument.Parse((await SendAsync(key, "GET", "/v1/collections/c/documents")).Body).RootElement;
                    var queue = body.GetProperty("queue");
                    if (queue.GetProperty("waiting").GetInt64() + queue.GetProperty("working").GetInt64() > 0) continue;
                    Assert.DoesNotContain(body.GetProperty("documents").EnumerateArray(), d => d.GetProperty("state").GetString() is "queued" or "reading" or "stored");
                    return;
                }
            }));
        }
    }

    [Fact]
    public async Task What_belongs_to_another_namespace_looks_as_if_it_were_not_there()
    {
        var mine = await KeyAsync("t1", "write");
        var theirs = await KeyAsync("t2", "write");
        await SendAsync(theirs, "PUT", "/v1/collections/secret", "{}");
        await SendAsync(theirs, "PUT", "/v1/collections/secret/documents/a.txt?wait=30", "비밀 문서");
        await SendAsync(theirs, "PUT", "/v1/collections/shared", "{}");
        await SendAsync(theirs, "PUT", "/v1/collections/shared/documents/a.txt?wait=30", "비밀 문서");
        await SendAsync(mine, "PUT", "/v1/collections/shared", "{}");
        var id = JsonDocument.Parse((await SendAsync(theirs, "POST", "/v1/collections/shared/documents/search", """{"query":"비밀"}""")).Body).RootElement.GetProperty("passages")[0].GetProperty("id").GetString();

        // Asked with my key, each of theirs is answered exactly as something that was never there.
        foreach (var (method, theirsPath, nowhere) in new[]
                 {
                     ("GET", "/v1/collections/secret", "/v1/collections/nosuch"),
                     ("DELETE", "/v1/collections/secret?confirm=secret", "/v1/collections/nosuch?confirm=nosuch"),
                     ("GET", "/v1/collections/secret/documents/a.txt", "/v1/collections/nosuch/documents/a.txt"),
                     ("GET", "/v1/collections/secret/tables/a.txt", "/v1/collections/nosuch/tables/a.txt"),
                     ("GET", "/v1/collections/shared/tables/b.txt", "/v1/collections/shared/tables/c.txt"),
                     ("GET", "/v1/collections/shared/documents/a.txt", "/v1/collections/shared/documents/b.txt"),
                     ("DELETE", "/v1/collections/shared/documents/a.txt", "/v1/collections/shared/documents/b.txt"),
                     ("GET", $"/v1/collections/shared/passages/{id}", "/v1/collections/shared/passages/0123456789abcdef0123456789abcdef/1/1"),
                 })
        {
            var (status, body) = await SendAsync(mine, method, theirsPath);
            var (absentStatus, absentBody) = await SendAsync(mine, method, nowhere);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal((absentStatus, absentBody.Replace("nosuch", "secret")), (status, body));
        }

        Assert.DoesNotContain("secret", (await SendAsync(mine, "GET", "/v1/collections")).Body);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(theirs, "GET", "/v1/collections/secret/documents/a.txt")).Status);
    }

    [Fact]
    public async Task A_read_key_asks_the_tables_of_a_workbook_over_plain_http()
    {
        await SendAsync(await KeyAsync("t1", "write"), "PUT", "/v1/collections/lists", "{}");
        await using var writer = await DocentClient.OpenAsync($"Endpoint={_server.Address};Key={await KeyAsync("t1", "write")}");
        await (await writer.Collections.GetAsync("lists")).Documents.PutAsync("창고/재고.xlsx", Docent.Quickstart.Workbook.Write(("재고", [["창고", "수량"], ["북", "10"], ["남", "2"], ["북", "7"]])));
        var read = await KeyAsync("t1", "read");

        var (status, tables) = await SendAsync(read, "GET", "/v1/collections/lists/tables/창고/재고.xlsx");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("""{"name":"재고","sheet":"재고","row_count":3,"columns":[{"name":"창고","letter":"A","kind":"text"},{"name":"수량","letter":"B","kind":"number"}],"columns_left_out":0}""", tables);

        var (answered, answer) = await SendAsync(read, "POST", "/v1/collections/lists/tables/창고%2F재고.xlsx", """{"sql":"SELECT sum(수량) AS n FROM 재고 WHERE 창고 = '북'"}""");
        Assert.Equal(HttpStatusCode.OK, answered);
        Assert.Contains("\"columns\":[\"n\"],\"rows\":[[\"17\"]],\"is_more\":false", answer);
        Assert.Contains("\"rows\":[{\"from\":2,\"to\":2},{\"from\":4,\"to\":4}],\"row_count\":2", answer);

        foreach (var (rule, body) in new[] { ("only_select", "{}"), ("invalid_sql", """{"sql":"SELECT 무게 FROM 재고"}"""), ("only_select", """{"sql":"DROP TABLE 재고"}""") })
            Refused(HttpStatusCode.BadRequest, rule, await SendAsync(read, "POST", "/v1/collections/lists/tables/창고/재고.xlsx", body));
    }

    [Fact]
    public async Task A_read_key_changes_nothing()
    {
        var write = await KeyAsync("t1", "write");
        var read = await KeyAsync("t1", "read");
        await SendAsync(write, "PUT", "/v1/collections/c", "{}");
        await SendAsync(write, "PUT", "/v1/collections/c/documents/a.txt?wait=30", "문서");

        foreach (var (method, path, body) in new[]
                 {
                     ("PUT", "/v1/collections/d", "{}"), ("DELETE", "/v1/collections/c?confirm=c", null), ("PUT", "/v1/collections/c/documents/b.txt", "문서"),
                     ("DELETE", "/v1/collections/c/documents/a.txt", null), ("POST", "/v1/collections/c/records", """{"records":[{"id":"a","text":"b"}]}"""),
                     ("DELETE", "/v1/collections/c/records/a", null), ("POST", "/v1/sync", null), ("POST", "/v1/collections/c/folder/begin", """{"folder":"/x"}"""),
                     ("PUT", "/v1/collections/c/folder/files/a.txt", "문서"), ("POST", "/v1/collections/c/folder/delete", """{"id":"x"}"""),
                 })
            Refused(HttpStatusCode.Forbidden, "read_only_key", await SendAsync(read, method, path, body));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(read, "GET", "/v1/collections/c/documents/a.txt")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(read, "POST", "/v1/collections/c/documents/search", """{"query":"문서"}""")).Status);
    }

    [Fact]
    public async Task Keys_are_issued_and_revoked_by_the_operator_and_kept_as_hashes_only()
    {
        var key = await KeyAsync("t1", "read");
        Refused(HttpStatusCode.Unauthorized, "missing_key", await SendAsync(null, "GET", "/v1"));
        Refused(HttpStatusCode.Unauthorized, "invalid_key", await SendAsync("dk_wrong", "GET", "/v1"));
        Refused(HttpStatusCode.Forbidden, "operator_only", await SendAsync(key, "GET", "/v1/keys"));
        Refused(HttpStatusCode.Forbidden, "operator_only", await SendAsync(key, "POST", "/v1/keys", """{"namespace":"t2","access":"write"}"""));
        Refused(HttpStatusCode.Forbidden, "operator_key", await SendAsync(RemoteStore.OperatorKey, "GET", "/v1/collections"));

        var listed = await SendAsync(RemoteStore.OperatorKey, "GET", "/v1/keys?namespace=t1");
        var id = JsonDocument.Parse(listed.Body).RootElement.GetProperty("keys")[0].GetProperty("id").GetString();
        Assert.DoesNotContain(key, listed.Body);
        Assert.DoesNotContain(key[3..], await _store.DumpAsync());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(key, "GET", "/v1")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(RemoteStore.OperatorKey, "DELETE", $"/v1/keys/{id}")).Status);
        Refused(HttpStatusCode.Unauthorized, "invalid_key", await SendAsync(key, "GET", "/v1"));
    }

    [Fact]
    public async Task A_namespace_goes_as_a_whole_and_leaves_the_others()
    {
        foreach (var ns in new[] { "t1", "t2" })
        {
            var key = await KeyAsync(ns, "write");
            await SendAsync(key, "PUT", "/v1/collections/c", "{}");
            await SendAsync(key, "PUT", "/v1/collections/c/documents/a.txt?wait=30", $"문서 {ns}-marker");
        }

        Refused(HttpStatusCode.BadRequest, "confirmation_required", await SendAsync(RemoteStore.OperatorKey, "DELETE", "/v1/namespaces?namespace=t1"));
        var (_, left) = await SendAsync(RemoteStore.OperatorKey, "DELETE", "/v1/namespaces?namespace=t1&confirm=t1");

        Assert.Equal("""{"namespace":"t1","collections":0,"records":0,"documents":0,"passages":0}""", left);
        Assert.Equal("""{"namespaces":[{"namespace":"t2","collections":1,"records":0,"documents":1,"passages":1}]}""", (await SendAsync(RemoteStore.OperatorKey, "GET", "/v1/namespaces")).Body);
        if (Behind is PostgresStore) Assert.DoesNotContain("t1-marker", await _store.DumpAsync());
    }

    [Fact]
    public async Task What_a_collection_holds_in_records_is_told_wherever_it_is_shown()
    {
        var (mine, theirs) = (await KeyAsync("t1", "write"), await KeyAsync("t2", "write"));
        foreach (var (key, name, records) in new[] { (mine, "a", 3), (mine, "b", 1), (theirs, "a", 2) })
        {
            await SendAsync(key, "PUT", $"/v1/collections/{name}", "{}");
            var put = string.Join(',', Enumerable.Range(0, records).Select(i => $$"""{"id":"r{{i}}","text":"기록 {{i}}"}"""));
            await SendAsync(key, "POST", $"/v1/collections/{name}/records", $$"""{"records":[{{put}}]}""");
        }

        var listed = JsonDocument.Parse((await SendAsync(mine, "GET", "/v1/collections")).Body).RootElement.GetProperty("collections");
        Assert.Equal([("a", 3, 0), ("b", 1, 0)], listed.EnumerateArray().Select(c => (c.GetProperty("name").GetString()!, c.GetProperty("records").GetInt32(), c.GetProperty("lagging_records").GetInt32())));
        foreach (var (method, body) in new[] { ("GET", null), ("PUT", "{}") })
            Assert.Equal(3, JsonDocument.Parse((await SendAsync(mine, method, "/v1/collections/a", body)).Body).RootElement.GetProperty("records").GetInt32());

        var namespaces = JsonDocument.Parse((await SendAsync(RemoteStore.OperatorKey, "GET", "/v1/namespaces")).Body).RootElement.GetProperty("namespaces");
        Assert.Equal([("t1", 4), ("t2", 2)], namespaces.EnumerateArray().Select(n => (n.GetProperty("namespace").GetString()!, n.GetProperty("records").GetInt32())));
    }

    [Theory]
    [InlineData("a/b.txt")]
    [InlineData("a%2Fb.txt")]
    [InlineData("100% 규정 (최종)+#1?.txt")]
    [InlineData("/documents/x&y=z.txt")]
    [InlineData("a//b.txt")]
    [InlineData("back\\slash.txt")]
    public async Task Names_arrive_as_they_are(string name)
    {
        await using var docent = await _store.OpenAsync();
        var collection = await docent.Collections.EnsureAsync("c");

        var put = await collection.Documents.PutAsync(name, "문서"u8.ToArray());
        await collection.PutAsync(new DocentRecord(name, "레코드"));

        Assert.Equal(name, put.Document.Name);
        Assert.Equal(name, Assert.Single(await collection.Documents.ListAsync()).Name);
        Assert.Equal("문서", (await collection.Documents.GetAsync(name))!.Text);
        Assert.Equal("레코드", (await collection.GetAsync(name))!.Text);
        Assert.True(await collection.Documents.DeleteAsync(name));
        Assert.True(await collection.DeleteAsync(name));
    }

    [Fact]
    public async Task A_wrong_address_or_key_is_refused_when_opening()
    {
        var key = await KeyAsync("t1", "read");
        foreach (var (connection, rule, item) in new[]
                 {
                     ("Endpoint=http://127.0.0.1:1;Key=k", "server_unavailable", "Endpoint"),
                     ($"Endpoint={_server.Address}/elsewhere;Key={key}", "invalid_connection_item", "Endpoint"),
                     ($"Endpoint={_server.Address};Key=dk_wrong", "invalid_key", "Key"),
                     ($"Endpoint={_server.Address};Key={RemoteStore.OperatorKey}", "operator_key", "Key"),
                 })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(() => DocentClient.OpenAsync(connection));
            Assert.Equal((rule, item), (refusal.Rule, refusal.Subject));
            Assert.DoesNotContain("dk_", refusal.ToString());
        }

        await using var docent = await DocentClient.OpenAsync($"Endpoint={_server.Address};Key={key}");
        Assert.Equal("t1", docent.Collections.Namespace);
        Assert.Equal((DocentErrorKind.Refused, "other_namespace"), Assert.Throws<DocentException>(() => docent.Namespace("t2")) is var other ? (other.Kind, other.Rule) : default);
    }

    [Theory]
    [InlineData("not json", "invalid_json")]
    [InlineData("", "invalid_json")]
    [InlineData("null", "invalid_json")]
    [InlineData("""{"query":7}""", "invalid_json")]
    [InlineData("""{"query":"\ud800"}""", "invalid_json")]
    [InlineData("{}", "empty_query")]
    [InlineData("""{"query":"x","top":0}""", "invalid_top")]
    [InlineData("""{"query":"x","where":{"team":null}}""", "attribute_type_mismatch")]
    [InlineData("""{"query":"x","where":{"team":{"a":1}}}""", "attribute_type_mismatch")]
    [InlineData("""{"query":"x","where":{"room":1}}""", "unknown_attribute")]
    public async Task A_body_that_makes_no_sense_is_refused_by_rule(string body, string rule)
    {
        var key = await KeyAsync("t1", "write");
        await SendAsync(key, "PUT", "/v1/collections/c", """{"attributes":[{"name":"team","type":"string"}]}""");

        Refused(HttpStatusCode.BadRequest, rule, await SendAsync(key, "POST", "/v1/collections/c/documents/search", body));
    }

    [Theory]
    [InlineData("DOCENT_CONNECTION", null, "missing_setting")]
    [InlineData("DOCENT_OPERATOR_KEY", null, "missing_setting")]
    [InlineData("DOCENT_OPERATOR_KEY", "short-secret", "invalid_setting")]
    [InlineData("DOCENT_MAX_UPLOAD_MB", "many", "invalid_setting")]
    public void A_wrong_setting_is_refused_by_name(string name, string? value, string rule)
    {
        var settings = new Dictionary<string, string?> { ["DOCENT_CONNECTION"] = "Data Source=x", ["DOCENT_OPERATOR_KEY"] = "0123456789abcdef", [name] = value };

        var refusal = Assert.Throws<DocentException>(() => ServerSettings.From(new Microsoft.Extensions.Configuration.ConfigurationManager().Add(settings)));

        Assert.Equal((rule, name), (refusal.Rule, refusal.Subject));
        Assert.DoesNotContain("short-secret", refusal.Message);
    }

    [Fact]
    public async Task What_the_server_does_not_know_is_refused_by_name()
    {
        var key = await KeyAsync("t10", "write");
        await SendAsync(key, "PUT", "/v1/collections/c", "{}");
        var (status, body) = await SendAsync(key, "POST", "/v1/collections/c/documents/search", """{"query":"x","wehre":{"a":"1"}}""");
        Refused(HttpStatusCode.BadRequest, "unknown_field", (status, body));
        var choice = await SendAsync(RemoteStore.OperatorKey, "POST", "/v1/keys", """{"namespace":"t10","access":"admin"}""");
        Refused(HttpStatusCode.BadRequest, "invalid_json", choice);
        Assert.Matches("read.*or.*write", choice.Body);
        Assert.Contains("wehre", body);
        foreach (var (method, path) in new[] { ("GET", "/v3/x.json"), ("GET", "/nothing"), ("POST", "/v1/collections/c/documents/form.txt") })
            Refused(HttpStatusCode.NotFound, "no_such_address", await SendAsync(key, method, path));
    }

    [Fact]
    public async Task An_address_that_is_not_the_servers_is_refused_when_opening()
    {
        var key = await KeyAsync("t11", "read");
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        await using var other = builder.Build();
        other.Urls.Add("http://127.0.0.1:0");
        other.Run(context => context.Response.WriteAsync("""{"hello":"world"}"""));
        await other.StartAsync(TestContext.Current.CancellationToken);
        foreach (var address in new[] { _server.Address + "/v1", _server.Address + "/mcp", other.Urls.First() })
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(() => DocentClient.OpenAsync($"Endpoint={address};Key={key}"));
            Assert.Equal(("invalid_connection_item", "Endpoint"), (refusal.Rule, refusal.Subject));
        }
    }

    [Fact]
    public async Task A_file_that_is_too_large_is_refused_also_when_its_sender_does_not_say_how_large_it_is()
    {
        await using var place = new SqliteStore();
        await using var server = await DocentServer.StartAsync(
            new ServerSettings { Connection = $"{await place.PlaceAsync()};{Store.Deterministic}", OperatorKey = RemoteStore.OperatorKey, MaxUpload = 1 << 20 }, "http://127.0.0.1:0", TestContext.Current.CancellationToken);
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", await RemoteStore.IssueAsync(server, "t1", "write"));
        await http.PutAsync(server.Address + "/v1/collections/c", new StringContent("{}"));
        foreach (var (size, refused) in new[] { (1 << 20, false), ((1 << 20) + 1, true) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, server.Address + "/v1/collections/c/documents/a.txt") { Content = new ByteArrayContent(new byte[size]) };
            request.Headers.TransferEncodingChunked = true;
            using var answer = await http.SendAsync(request);
            // A file that is taken may already have been read when the answer is sent: 200 rather than 202.
            Assert.Contains(answer.StatusCode, refused ? [HttpStatusCode.RequestEntityTooLarge] : new[] { HttpStatusCode.Accepted, HttpStatusCode.OK });
        }
    }

    [Fact]
    public async Task The_description_of_the_interface_has_every_address_and_the_key_it_takes()
    {
        var (status, body) = await SendAsync(null, "GET", "/openapi.json");
        var document = JsonDocument.Parse(body).RootElement;
        var described = document.GetProperty("paths").EnumerateObject().SelectMany(p => p.Value.EnumerateObject().Select(m => (Path: p.Name, Method: m.Name.ToUpperInvariant(), Body: m.Value))).ToList();

        // The calls of docent's own client are left out: they change with it.
        var answered = _server.Endpoints.OfType<RouteEndpoint>().SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} /{e.RoutePattern.RawText!.Trim('/').Replace("**", "")}"))
            .Where(a => !a.Contains("/mcp") && !(a.Contains("/folder/") && !a.EndsWith("/folder/sync")));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(answered.Order(StringComparer.Ordinal), described.Select(d => $"{d.Method} {d.Path}").Order(StringComparer.Ordinal));

        var references = System.Text.RegularExpressions.Regex.Matches(body, "\"\\$ref\":\"#/([^\"]*)\"").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(references);
        foreach (var reference in references)
        {
            var at = document;
            foreach (var step in reference.Split('/')) Assert.True(at.ValueKind == JsonValueKind.Array ? int.Parse(step) < at.GetArrayLength() && (at = at[int.Parse(step)]).ValueKind != JsonValueKind.Undefined : at.TryGetProperty(step, out at), reference);
        }

        var (reader, writer) = (await KeyAsync("t9", "read"), await KeyAsync("t9", "write"));
        foreach (var (path, method, operation) in described.Where(d => !d.Body.TryGetProperty("security", out _)))
        {
            var address = System.Text.RegularExpressions.Regex.Replace(path, @"\{\w+\}", "x");
            Refused(HttpStatusCode.Unauthorized, "missing_key", await SendAsync(null, method, address, "{}"));
            var takes = operation.GetProperty("description").GetString();
            var (_, answer) = await SendAsync(reader, method, address, "{}");
            Assert.Equal(takes == "Takes a key that may write.", answer.Contains("\"read_only_key\""));
            (_, answer) = await SendAsync(writer, method, address, "{}");
            Assert.Equal(takes == "Takes the operator key.", answer.Contains("\"operator_only\""));
        }
    }

    private static void Refused(HttpStatusCode status, string rule, (HttpStatusCode Status, string Body) answer)
    {
        Assert.Equal((status, rule), (answer.Status, JsonDocument.Parse(answer.Body).RootElement.GetProperty("rule").GetString()));
    }

    private Task<string> KeyAsync(string ns, string access) => RemoteStore.IssueAsync(_server, ns, access);

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string? key, string method, string path, string? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), _server.Address + path);
        if (key is not null) request.Headers.Authorization = new("Bearer", key);
        if (body is not null) request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        using var answer = await _http.SendAsync(request);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }
}

internal static class SettingsExtensions
{
    public static Microsoft.Extensions.Configuration.IConfiguration Add(this Microsoft.Extensions.Configuration.ConfigurationManager manager, IDictionary<string, string?> settings)
    {
        foreach (var (name, value) in settings) manager[name] = value;
        return manager;
    }
}
