using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>What programs without the client do: files, keys and tenants over HTTP.</summary>
internal sealed partial class ServerScenarios
{
    private const string Characters = "Embedding=deterministic";

    public async Task Upload()
    {
        Title("server-upload — files over HTTP, with curl alone");
        await using var model = MockModelServer.Start();
        model.Delay = TimeSpan.FromMilliseconds(400);
        await using var server = await StartAsync("upload", Scenarios.RemoteEmbedding(model), new() { Settings = ["DOCENT_READERS=1"] });
        var key = await server.IssueAsync("t1", "write");
        using var folder = await SampleFolder.ReadableAsync();
        folder.CopyIn("unreadable");
        folder.Write("plant-handbook.md", LongText.Write(out _));
        var curl = new Curl(server.Address, key, folder.Path);

        Say("Create a collection, and upload five files:");
        await curl.RunAsync("-X", "PUT", "$URL/v1/collections/manuals", "--json", "{}");
        var sent = new[] { "plant-handbook.md", "공정/oven-manual.pdf", "공정/mold-check.docx", "인사/leave-rule.hwpx", "contract.pdf" };
        var answers = new List<JsonElement>();
        foreach (var name in sent) answers.Add(await curl.RunAsync("-T", name, $"$URL/v1/collections/manuals/documents/{Escape(name)}"));
        Check("every file was accepted at once, and none was read yet or found", answers.All(a => a.GetProperty("state").GetString() is "queued" or "reading"));

        Say("Ask how far they are, until nothing is on its way:");
        var seen = new Dictionary<string, List<string>>();
        for (var shown = ""; ;)
        {
            var body = await curl.RunAsync(quiet: true, "$URL/v1/collections/manuals/documents");
            foreach (var document in body.GetProperty("documents").EnumerateArray())
            {
                var states = seen.TryGetValue(Text(document, "name"), out var list) ? list : seen[Text(document, "name")] = [];
                if (states.LastOrDefault() != State(document)) states.Add(State(document));
            }

            var now = string.Join(" · ", body.GetProperty("documents").EnumerateArray().Select(d => $"{Text(d, "name")} {State(d)}"));
            if (now != shown) Show(shown = now);
            var queue = body.GetProperty("queue");
            if (queue.GetProperty("waiting").GetInt32() + queue.GetProperty("working").GetInt32() == 0) break;
            await Task.Delay(30);
        }

        // Reading a small file takes milliseconds, so asking can miss "reading" and see "stored": read, and not in the index yet.
        string[] way = ["queued", "reading", "stored", "searchable"];
        var readable = seen.Where(d => d.Key != "contract.pdf").Select(d => d.Value.Select(s => Array.IndexOf(way, s)).ToArray()).ToArray();
        Check("they went from queued over reading or stored to searchable, and never back",
            readable.All(steps => steps[^1] == 3 && steps.Zip(steps.Skip(1)).All(p => p.First < p.Second)) && readable.Any(steps => steps.Contains(0)) && readable.Any(steps => steps.Contains(1) || steps.Contains(2)));
        Check("the file with a password is not_readable (encrypted)", seen["contract.pdf"][^1] == "not_readable (encrypted)");

        Say("Search:");
        var found = await curl.RunAsync("$URL/v1/collections/manuals/documents/search", "--json", """{"query":"금형 온도는 몇 도로 관리하나요?","top":1}""");
        Check("the passage is found, and the answer names the file that could not be read", found.GetRawText().Contains("금형 온도는 175 ℃ ± 5 ℃로 관리한다.") && found.GetProperty("explanation").GetProperty("not_covered")[0].GetProperty("name").GetString() == "contract.pdf");

        Say("Upload another text under the same name, and wait for it:");
        folder.Write("공정/mold-check.docx.txt", "이제 금형 온도는 190 ℃로 관리한다.");
        await curl.RunAsync("-T", "공정/mold-check.docx.txt", "$URL/v1/collections/manuals/documents/plant-handbook.md?wait=60");
        found = await curl.RunAsync(quiet: true, "$URL/v1/collections/manuals/documents/search", "--json", """{"query":"옥상 물탱크 청소는 시설팀","top":50}""");
        var of = found.GetProperty("passages").EnumerateArray().Where(p => Text(p.GetProperty("document"), "name") == "plant-handbook.md").ToArray();
        Check("the document answers with its new text only", of is [var only] && Text(only, "text").Contains("190"));

        Say("Delete one file, then the collection:");
        await curl.RunAsync("-X", "DELETE", $"$URL/v1/collections/manuals/documents/{Escape("공정/mold-check.docx")}");
        found = await curl.RunAsync(quiet: true, "$URL/v1/collections/manuals/documents/search", "--json", """{"query":"금형 온도는 175 ℃","top":50}""");
        Check("nothing of the deleted file is found", !found.GetRawText().Contains("mold-check"));
        await curl.RunAsync("-X", "DELETE", "$URL/v1/collections/manuals?confirm=manuals");
        await curl.RunAsync("-X", "PUT", "$URL/v1/collections/manuals", "--json", "{}");
        found = await curl.RunAsync("$URL/v1/collections/manuals/documents/search", "--json", """{"query":"오븐 온도"}""");
        Check("nothing of the collection is found, also when there is a new one of that name", found.GetProperty("passages").GetArrayLength() == 0);
    }

    public async Task Keys()
    {
        Title("server-keys — a key opens one namespace; what is in another one does not exist");
        await using var server = await StartAsync("keys", Characters);
        var (t1, t2, reader) = (await server.IssueAsync("t1", "write"), await server.IssueAsync("t2", "write"), await server.IssueAsync("t1", "read"));
        foreach (var (key, collection, text) in new[] { (t1, "shared", "1번 고객의 납품 단가"), (t2, "shared", "2번 고객의 납품 단가"), (t2, "secret", "2번 고객의 비밀 계획") })
        {
            await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/{collection}", "{}");
            await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/{collection}/documents/price.txt?wait=60", file: Encoding.UTF8.GetBytes(text));
            await server.SendAsync(key, HttpMethod.Post, $"/v1/collections/{collection}/records", $$"""{"records":[{"id":"r-{{collection}}","text":"{{text}}"}]}""");
        }

        Say("With a key that only reads:");
        foreach (var (method, path, body) in new[] { (HttpMethod.Put, "/v1/collections/shared/documents/new.txt", "x"), (HttpMethod.Delete, "/v1/collections/shared/documents/price.txt", null), (HttpMethod.Delete, "/v1/collections/shared?confirm=shared", null) })
        {
            var answer = await server.SendAsync(reader, method, path, body);
            Show($"{method} {path} → {answer.Status} {answer.Rule}");
            Check("refused with rule read_only_key", answer.Rule == "read_only_key");
        }

        Check("it searches", (await server.SendAsync(reader, HttpMethod.Post, "/v1/collections/shared/documents/search", """{"query":"납품 단가"}""")).Body.Contains("1번 고객의 납품 단가"));

        Say("With the key of t1, for what only t2 has and for what nobody has:");
        var theirs = Text((await server.SendAsync(t2, HttpMethod.Post, "/v1/collections/shared/documents/search", """{"query":"단가","top":1}""")).Json.GetProperty("passages")[0], "id");
        var nobodys = new string('0', theirs.IndexOf('/')) + theirs[theirs.IndexOf('/')..];
        foreach (var (method, there, nowhere, body) in new (HttpMethod, string, string, string?)[]
                 {
                     (HttpMethod.Get, "/v1/collections/secret", "/v1/collections/nobody", null),
                     (HttpMethod.Get, "/v1/collections/secret/documents", "/v1/collections/nobody/documents", null),
                     (HttpMethod.Post, "/v1/collections/secret/documents/search", "/v1/collections/nobody/documents/search", """{"query":"계획"}"""),
                     (HttpMethod.Get, "/v1/collections/shared/records/r-secret", "/v1/collections/shared/records/r-nobody", null),
                     (HttpMethod.Get, $"/v1/collections/shared/passages/{theirs}", $"/v1/collections/shared/passages/{nobodys}", null),
                     (HttpMethod.Delete, "/v1/collections/secret?confirm=secret", "/v1/collections/nobody?confirm=nobody", null),
                 })
        {
            var one = await server.SendAsync(t1, method, there, body);
            var other = await server.SendAsync(t1, method, nowhere, body);
            Show($"{method} {there} → {one.Status} {one.Rule}");
            Check("the answer is the one for what nobody has, to the character", one.Status == other.Status && one.Status == 404 && one.Body.Replace("secret", "nobody") == other.Body);
        }

        Say("Without a key, and with one that was revoked:");
        Check("no key: 401", (await server.SendAsync(null, HttpMethod.Get, "/v1/collections")).Status == 401);
        var keys = (await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Get, "/v1/keys?namespace=t1")).Json.GetProperty("keys").EnumerateArray().Single(k => Text(k, "access") == "read");
        await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Delete, $"/v1/keys/{Text(keys, "id")}");
        Check("the revoked key is refused from the next request on", (await server.SendAsync(reader, HttpMethod.Get, "/v1/collections")).Rule == "invalid_key");
        Check("the operator's key opens no documents", (await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Get, "/v1/collections")).Status is 401 or 403);

        Say("Delete t1 as a whole:");
        var left = await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Delete, "/v1/namespaces?namespace=t1&confirm=t1");
        Show(left.Body);
        Check("nothing is left of it", new[] { "collections", "records", "documents", "passages" }.All(n => left.Json.GetProperty(n).GetInt64() == 0));
        Check("t2 has what it had", (await server.SendAsync(t2, HttpMethod.Post, "/v1/collections/shared/documents/search", """{"query":"단가"}""")).Body.Contains("2번 고객의 납품 단가"));

        Say("Look for the keys in what the server has stored:");
        var stored = await StoredAsync(server, "keys");
        Check($"none is there as it is ({stored.Sum(f => f.LongLength):N0} bytes looked through)", stored.Length > 0 && new[] { t1, t2, reader, t2[3..], ServerContainer.OperatorKey }.All(k => stored.All(f => f.AsSpan().IndexOf(Encoding.UTF8.GetBytes(k)) < 0)));
    }

    public async Task Restart()
    {
        Title("server-restart — a file that was accepted is not lost");
        const int files = 30;
        await using var model = MockModelServer.Start();
        await using var server = await StartAsync("restart", Scenarios.RemoteEmbedding(model), new() { Settings = ["DOCENT_READERS=2"] });
        var key = await server.IssueAsync("t1", "write");
        var locked = await File.ReadAllBytesAsync(Path.Combine(SampleFolder.Source, "unreadable", "contract.pdf"));
        string TextOf(int i) => $"설비 {i}번의 점검 기록: 진동 {i * 7 % 17} mm/s, 온도 {40 + i} ℃.\n" + string.Concat(Enumerable.Repeat($"{i}번 설비는 특이 사항이 없다. ", 40));

        Say("Upload the files into another collection first, without interruption, to compare with:");
        await FillAsync("once");
        await server.SettledAsync();

        Say($"Upload {files} files and one with a password, and end the server on the way:");
        model.Delay = TimeSpan.FromMilliseconds(400);
        await FillAsync("c");
        while (await CountAsync("searchable") < 5) await Task.Delay(50);
        await server.KillAsync();
        model.Delay = TimeSpan.FromMilliseconds(10);
        await server.StartAgainAsync();
        var kept = await CountAsync("searchable");
        Show($"killed and started again with {kept} of {files} files searchable");
        Check("it was in the middle", kept is >= 5 and < files);

        Say("Wait until nothing is on its way:");
        var status = await server.SettledAsync();
        var read = status.GetProperty("files_read_since_start").GetInt32();
        Show($"{await CountAsync("searchable")} searchable · {await CountAsync("not_readable")} not readable · {read} files read since the start");
        Check("no accepted file is missing", await CountAsync("searchable") == files && await CountAsync("not_readable") == 1);
        Check("those that were done, and the one with a password, were not read again", read <= files - kept);
        Check("a search finds the same as without the interruption", await FoundAsync("c") == await FoundAsync("once"));

        Say("Start it once more, with nothing to do:");
        await server.KillAsync();
        await server.StartAgainAsync();
        await Task.Delay(1500);
        Check("0 files are read", (await server.SettledAsync()).GetProperty("files_read_since_start").GetInt32() == 0);
        var hex = Encoding.UTF8.GetBytes(Convert.ToHexStringLower(locked.AsSpan(200, 64)));
        bool IsGone(byte[][] stored) => stored.Length > 0 && stored.All(f => f.AsSpan().IndexOf(locked.AsSpan(200, 64)) < 0 && f.AsSpan().IndexOf(hex) < 0);
        var isGone = false;
        for (var i = 0; i < 10 && !(isGone = IsGone(await StoredAsync(server, "restart"))); i++) await Task.Delay(1000);
        Check("nothing of the uploaded files is left, only their text", isGone);

        async Task FillAsync(string collection)
        {
            await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/{collection}", "{}");
            var accepted = new List<int> { (await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/{collection}/documents/locked.pdf", file: locked)).Status };
            for (var i = 1; i <= files; i++) accepted.Add((await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/{collection}/documents/{i:00}.txt", file: Encoding.UTF8.GetBytes(TextOf(i)))).Status);
            Check($"all {files + 1} were accepted", accepted.All(s => s is 200 or 202));
        }

        async Task<int> CountAsync(string state) => (await server.SendAsync(key, HttpMethod.Get, "/v1/collections/c/documents")).Json.GetProperty("documents").EnumerateArray().Count(d => Text(d, "state") == state);

        async Task<string> FoundAsync(string collection)
        {
            var found = new List<string>();
            foreach (var query in new[] { "설비 7번의 점검 기록", "온도 63 ℃", "특이 사항" })
                found.AddRange((await server.SendAsync(key, HttpMethod.Post, $"/v1/collections/{collection}/documents/search", $$"""{"query":"{{query}}","top":100}""")).Json.GetProperty("passages").EnumerateArray()
                    .Select(p => $"{query} {p.GetProperty("score").GetDouble():0.0000} {Text(p.GetProperty("document"), "name")} {p.GetProperty("start")} {Text(p, "text")}").Order(StringComparer.Ordinal));
            return string.Join('\n', found);
        }
    }

    public async Task Share()
    {
        Title("server-share — one tenant's load does not hold up another");
        const int files = 300, most = 2;
        await using var model = MockModelServer.Start();
        model.Delay = TimeSpan.FromMilliseconds(40);
        await using var server = await StartAsync("share", Scenarios.RemoteEmbedding(model), new() { Settings = [$"DOCENT_MAX_MODEL_CALLS={most}"] });
        var (t1, t2) = (await server.IssueAsync("t1", "write"), await server.IssueAsync("t2", "write"));
        foreach (var key in new[] { t1, t2 }) await server.SendAsync(key, HttpMethod.Put, "/v1/collections/c", "{}");

        Say($"t1 uploads {files} files, and right after it t2 uploads one:");
        await Parallel.ForAsync(0, files, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, _) =>
            await server.SendAsync(t1, HttpMethod.Put, $"/v1/collections/c/documents/{i:000}.txt", file: Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"보고서 {i}의 내용이다. ", 200)))));
        var watch = Stopwatch.StartNew();
        await server.SendAsync(t2, HttpMethod.Put, "/v1/collections/c/documents/only.txt", file: "단 하나의 문서"u8.ToArray());
        while (!(await server.SendAsync(t2, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"단 하나"}""")).Body.Contains("only.txt")) await Task.Delay(50);
        var waited = watch.Elapsed;
        var status = (await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Get, "/v1/status")).Json;
        Show($"t2 found its file after {waited.TotalSeconds:0.0} s; the server says meanwhile:");
        Show(status.GetRawText());
        var queue = status.GetProperty("queue");
        Check("t1 is not done yet", queue.GetProperty("waiting").GetInt32() > 0);
        Check("the status has the number waiting, how long the first has waited, and how many are stored but not indexed", queue.TryGetProperty("oldest_waiting_seconds", out _) && status.TryGetProperty("lagging_documents", out _));
        await server.SettledAsync();
        Show($"t1 is done after {watch.Elapsed.TotalSeconds:0.0} s · most requests at the model at once: {model.MostAtOnce}, allowed: {most}");
        Check("the model never got more requests at once than allowed", model.MostAtOnce <= most);
        Check("all of t1 is searchable", (await server.SendAsync(t1, HttpMethod.Get, "/v1/collections/c")).Json.GetProperty("documents").GetProperty("searchable").GetInt32() == files);
    }

    /// <summary>A server with an instance of its own, with nothing in it.</summary>
    private async Task<ServerContainer> StartAsync(string suffix, string embedding, ServerContainer.More? more = null)
    {
        var server = await ServerContainer.StartAsync(options.Beside("server_" + suffix, embedding), more);

        // A PostgreSQL instance outlives the container.
        foreach (var ns in new[] { "t1", "t2", "default" }) await server.SendAsync(ServerContainer.OperatorKey, HttpMethod.Delete, $"/v1/namespaces?namespace={ns}&confirm={ns}");
        return server;
    }

    /// <summary>Everything the server has stored, to look for what must not be there.</summary>
    private Task<byte[][]> StoredAsync(ServerContainer server, string suffix) =>
        Options.FolderOf(options.Connection) is null ? PostgresDump.ReadAsync(options.Beside("server_" + suffix, "")) : server.DataAsync();

    private static string Escape(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));

    private static string Text(JsonElement body, string name) => body.GetProperty(name).GetString()!;

    private static string State(JsonElement document) => document.TryGetProperty("reason", out var reason) && Text(document, "state") == "not_readable" ? $"not_readable ({reason})" : Text(document, "state");

    /// <summary>Runs curl, and shows the command with the address and the key as variables.</summary>
    private sealed class Curl(string address, string key, string folder)
    {
        public Task<JsonElement> RunAsync(params string[] arguments) => RunAsync(quiet: false, arguments);

        public async Task<JsonElement> RunAsync(bool quiet, params string[] arguments)
        {
            if (!quiet) Show($"$ curl -H \"Authorization: Bearer $KEY\" {string.Join(' ', arguments.Select(a => a.Contains('{') ? $"'{a}'" : a.Contains('$') || a.Contains(' ') ? $"\"{a}\"" : a))}");
            var start = new ProcessStartInfo("curl", ["-sS", "-H", $"Authorization: Bearer {key}", .. arguments.Select(a => a.Replace("$URL", address))]) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = folder };
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException($"curl ended with {process.ExitCode}.");
            if (!quiet) Show(output.Length == 0 ? "(done)" : output.Length > 700 ? output[..700] + "…" : output);
            return output.Length == 0 ? default : JsonDocument.Parse(output).RootElement;
        }
    }
}
