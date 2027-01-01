using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>What whoever runs the server needs to rely on.</summary>
internal sealed partial class ServerScenarios
{
    public async Task Offline()
    {
        Title("server-offline — a network without a way out, and the model from an image of its own");
        const string image = "docent-quickstart-model", connection = "Data Source=/data; Embedding=local; Model=/models/multilingual-e5-small";
        var id = $"docent-quickstart-{Guid.NewGuid().ToString("N")[..8]}";
        await ServerContainer.BuiltAsync();
        await Docker.BuildAsync(image, "Dockerfile.model", "--build-arg", $"DOCENT={ServerContainer.Image}");
        await Docker.RunAsync("network", "create", "--internal", id);
        await Docker.RunAsync("volume", "create", id);
        try
        {
            Say("Start without the model:");
            var shut = new ServerContainer.More { Network = id, Models = id };
            var said = await ServerContainer.RefusalAsync(connection, shut);
            Show(said);
            Check("it does not start, and says what is missing and where", said.Contains("embedding_model_not_found") && said.Contains("/models/multilingual-e5-small"));

            Say("Fill the volume from the image of the model, and take one file away:");
            await Docker.RunAsync("volume", "rm", id);
            var files = await Docker.RunAsync("create", "--platform", Docker.Platform, "--volume", $"{id}:/models", image, "files");
            await Docker.RunAsync("rm", files.Split('\n')[^1]);
            var origin = await InVolumeAsync("cat", "/models/multilingual-e5-small/docent-source.txt", "/models/multilingual-e5-small/NOTICE.md");
            Show(string.Join('\n', origin.Split('\n').Take(3)));
            Check("beside the model stand the commit it is from and its license", Regex.IsMatch(origin, "\ncommit [0-9a-f]{40}\n") && origin.Contains("## MIT License"));
            await InVolumeAsync("mv", "/models/multilingual-e5-small/config.json", "/models/config.json");
            said = await ServerContainer.RefusalAsync(connection, shut);
            Show(said);
            Check("it does not start, and names the file", said.Contains("embedding_model_incomplete") && said.Contains("'config.json'"));

            Say("Put it back, and start:");
            await InVolumeAsync("mv", "/models/config.json", "/models/multilingual-e5-small/config.json");
            await using var server = await ServerContainer.StartAsync(connection, shut);
            var key = await server.IssueAsync("t1", "write");
            await server.SendAsync(key, HttpMethod.Put, "/v1/collections/manuals", "{}");
            using var folder = await SampleFolder.ReadableAsync();
            foreach (var file in Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(folder.Path, file).Replace('\\', '/');
                var answer = await server.SendAsync(key, HttpMethod.Put, $"/v1/collections/manuals/documents/{Escape(name)}?wait=60", file: await File.ReadAllBytesAsync(file));
                Show($"{name}: {State(answer.Json)}");
            }

            foreach (var (question, name) in new[]
                     {
                         ("경화 오븐은 몇 도에서 몇 시간 유지하나요?", "공정/oven-manual.pdf"), ("금형 온도는 몇 도로 관리하나요?", "공정/mold-check.docx"), ("출장 가면 숙박비는 하룻밤에 얼마까지 나오나요?", "인사/travel-cost.doc"),
                         ("연차휴가는 며칠 전까지 신청해야 하나요?", "인사/leave-rule.hwpx"), ("원본 HWP 파일의 내용", "source.hwp"), ("에폭시 수지를 다룰 때 어떤 장갑을 끼나요?", "안전/protective-gear.md"), ("지하 주차장은 언제까지 공사하나요?", "parking-notice.txt"),
                     })
            {
                var best = (await server.SendAsync(key, HttpMethod.Post, "/v1/collections/manuals/documents/search", $$"""{"query":"{{question}}","top":1}""")).Json.GetProperty("passages")[0];
                Check($"«{question}» → {name}", Text(best.GetProperty("document"), "name") == name);
            }

            var (connections, datagrams) = await server.OutgoingAsync();
            Show($"connections the server tried to open: {connections} · datagrams it sent, such as for names: {datagrams}");
            Check("it never tried to reach anything", (connections, datagrams) == (0, 0));
        }
        finally
        {
            await Docker.TryAsync("volume", "rm", id);
            await Docker.TryAsync("network", "rm", id);
        }

        Task<string> InVolumeAsync(params string[] command) => Docker.RunAsync(["run", "--rm", "--volume", $"{id}:/models", ServerContainer.Tools, .. command]);
    }

    public async Task Rerank()
    {
        Title("server-rerank — a second model orders the first results, and may fail");
        await using var model = MockModelServer.Start();
        var reranking = $"{Characters}; Rerank Endpoint={model.Endpoint}; Rerank Model={MockModelServer.RerankModel}; Rerank Timeout=2";
        await using var server = await StartAsync("rerank", reranking);
        await using var docent = await DocentClient.OpenAsync(await server.ConnectAsync("t1"));
        var notes = await docent.Collections.EnsureAsync("notes");
        DocentRecord[] records = [.. Enumerable.Range(1, 30).Select(i => new DocentRecord($"n-{i:00}", $"예산 검토 {i}차 회의 메모: {(i == 17 ? "결재선 변경" : "인건비 점검")}"))];
        await notes.PutAsync(records);

        Say("Without the reranker, from a server that has none:");
        await using var plainServer = await StartAsync("plain", Characters);
        await using var plain = await DocentClient.OpenAsync(await plainServer.ConnectAsync("t1"));
        var others = await plain.Collections.EnsureAsync("notes");
        await others.PutAsync(records);
        var before = await others.SearchAsync("예산 검토 1차 회의", top: 30);
        Show(before.Explanation);
        Check("the explanation says that none ran", before.Explanation.Rerank is null && before.Explanation.ToString()!.Contains("no rerank"));

        Say("With it; the reranker likes «결재선»:");
        model.Prefer = "결재선";
        var found = await notes.SearchAsync("예산 검토 1차 회의", top: 30);
        foreach (var hit in found.Hits.Take(3)) Show(hit);
        Show(found.Explanation);
        Check($"n-17 comes first, and was number {before.Hits.ToList().FindIndex(h => h.Id == "n-17") + 1} without it", found.Hits[0].Id == "n-17" && before.Hits[0].Id != "n-17");
        Check("what came after the first 20 stays where it was", found.Hits.Skip(20).Select(h => h.Id).SequenceEqual(before.Hits.Skip(20).Select(h => h.Id)));
        Check($"the explanation says that {MockModelServer.RerankModel} judged 20", found.Explanation.Rerank is { Model: MockModelServer.RerankModel, Judged: 20, Problem: null });

        foreach (var (what, set) in new (string, Action)[] { ("The reranker answers with an error", () => model.RerankTrouble = 503), ("The reranker takes too long", () => (model.RerankTrouble, model.RerankDelay) = (null, TimeSpan.FromSeconds(8))) })
        {
            Say($"{what}:");
            set();
            found = await notes.SearchAsync("예산 검토 1차 회의", top: 30);
            Show(found.Explanation);
            Check("the search answers, in the order it has without a reranker", found.Hits.Select(h => h.Id).SequenceEqual(before.Hits.Select(h => h.Id)));
            Check("and says that it went without, and why", found.Explanation.Rerank is { Judged: 0, Problem: not null });
        }

        Say("Start a server with a reranker whose scores have nothing to do with the texts:");
        await using var muddled = MockModelServer.Start();
        muddled.Muddled = true;
        var said = await ServerContainer.RefusalAsync(options.Beside("server_rerank", $"{Characters}; Rerank Endpoint={muddled.Endpoint}; Rerank Model={MockModelServer.RerankModel}"));
        Show(said);
        Check("it does not start, and names the reranker", said.Contains("rerank_cannot_tell") && said.Contains(MockModelServer.RerankModel));
    }

    public async Task Quiet()
    {
        Title("server-quiet — names and numbers in the log; no text, no question, no key");
        const string text = "TEXTMARK", question = "QUESTIONMARK", wrong = "dk_KEYMARK";
        await using var model = MockModelServer.Start();
        var database = $"docent-quickstart-{Guid.NewGuid().ToString("N")[..8]}";
        try
        {
            Say("Start a server on a database of its own, so that both can go away:");
            await using var server = await OnDatabaseAsync(database, Scenarios.RemoteEmbedding(model));
            var key = await server.IssueAsync("t1", "write");
            await server.SendAsync(key, HttpMethod.Put, "/v1/collections/c", "{}");
            foreach (var (method, path, by, body) in new (HttpMethod, string, string?, string?)[]
                     {
                         (HttpMethod.Put, "/v1/collections/c/documents/oven.txt?wait=30", key, text), (HttpMethod.Put, "/v1/collections/c/documents/broken.pdf?wait=30", key, text),
                         (HttpMethod.Post, "/v1/collections/c/records", key, $$"""{"records":[{"id":"r","text":"{{text}}","attributes":{"{{text}}":"x"} } ]}"""), (HttpMethod.Post, "/v1/collections/c/records", key, text),
                         (HttpMethod.Post, "/v1/collections/c/documents/search", key, $$"""{"query":"{{question}}"}"""), (HttpMethod.Get, $"/v1/collections/c/documents/search?query={question}", key, null),
                         (HttpMethod.Get, $"/{question}?key={wrong}", null, null), (HttpMethod.Get, "/v1/collections", wrong, null), (HttpMethod.Get, "/health", null, null), (HttpMethod.Get, "/health/live", null, null),
                     }) Show($"{method} {path} → {(await server.SendAsync(by, method, path, body)).Status}");
            await using (var agent = await AgentAsync(server, "read")) await CallAsync(agent, "search", new { query = question });

            Say("Ask for the health; then again with the model away, and with the database away:");
            await HealthAsync(200, "answers", "answers");
            model.Trouble = 500;
            await server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/documents/search", $$"""{"query":"{{question}}"}""");
            await HealthAsync(503, "answers", "does_not_answer");
            model.Trouble = null;
            await Task.Delay(1500);
            await Docker.RunAsync("pause", database);
            await HealthAsync(503, "does_not_answer", "answers");
            await Docker.RunAsync("unpause", database);
            await HealthAsync(200, "answers", "answers");

            Say("The log:");
            var log = await server.LogAsync();
            Show(log);
            Check("the text, the question and the keys are not in it", new[] { text, question, "KEYMARK", key, key[3..], ServerContainer.OperatorKey }.All(m => !log.Contains(m, StringComparison.OrdinalIgnoreCase)));
            Check("the names of the documents are", log.Contains("oven.txt") && log.Contains("broken.pdf"));
            Check("that somebody asked for the health is not", !log.Contains("/health"));

            async Task HealthAsync(int status, string store, string answers)
            {
                await Task.Delay(1500);
                var health = await server.SendAsync(null, HttpMethod.Get, "/health");
                Show(health.Body);
                Check($"{status}: the store {store}, the model {answers}", health.Status == status && Text(health.Json, "store") == store && Text(health.Json, "model") == answers);
            }
        }
        finally
        {
            await Docker.TryAsync("rm", "--force", "--volumes", database);
        }
    }

    public async Task Swap()
    {
        Title("server-swap — another model beside the one in use");
        await using var model = MockModelServer.Start();
        using var folder = await SampleFolder.ReadableAsync();
        await using var old = await StartAsync("old", Characters);
        var connection = await old.ConnectAsync("t1");
        await FillAsync(connection);
        await AskAsync(connection);

        Say("Start a second server with another model and a store of its own, and fill it while the first one answers:");
        await using var next = await StartAsync("next", Scenarios.RemoteEmbedding(model));
        model.Delay = TimeSpan.FromMilliseconds(100);
        var replacement = await next.ConnectAsync("t1");
        var filling = FillAsync(replacement);
        var (asked, answered) = (0, 0);
        await using (var docent = await DocentClient.OpenAsync(connection))
        {
            var manuals = await docent.Collections.GetAsync("manuals");
            while (!filling.IsCompleted)
            {
                asked++;
                if ((await manuals.Documents.SearchAsync("금형 온도는 175 ℃", top: 1)).Passages is [{ Document.Name: "공정/mold-check.docx" }]) answered++;
            }
        }

        await filling;
        Check($"the first one answered every time it was asked meanwhile ({asked})", asked > 0 && asked == answered);

        Say("Compare the two, and give the program the other connection string:");
        await using (var one = await DocentClient.OpenAsync(connection))
        await using (var other = await DocentClient.OpenAsync(replacement))
        {
            var (first, second) = (await (await one.Collections.GetAsync("manuals")).Documents.CountAsync(), await (await other.Collections.GetAsync("manuals")).Documents.CountAsync());
            Show($"{one.EmbeddingSpace}: {first.Documents} documents, {first.Searchable} searchable");
            Show($"{other.EmbeddingSpace}: {second.Documents} documents, {second.Searchable} searchable");
            Check("both have the same number, all searchable", first.Documents == second.Documents && second.Searchable == second.Documents && one.EmbeddingSpace != other.EmbeddingSpace);
        }

        await AskAsync(replacement);

        Say("Start a server with the new model on the old store:");
        var said = await ServerContainer.RefusalAsync(options.Beside("server_old", Scenarios.RemoteEmbedding(model)), new() { Volume = old.Name });
        Show(said);
        Check("it does not start: the spaces differ", said.Contains("embedding_space_mismatch"));

        async Task FillAsync(string at)
        {
            await using var docent = await DocentClient.OpenAsync(at);
            await (await docent.Collections.EnsureAsync("manuals")).Documents.SyncFolderAsync(folder.Path);
        }

        static async Task AskAsync(string at)
        {
            await using var docent = await DocentClient.OpenAsync(at);
            var found = await (await docent.Collections.GetAsync("manuals")).Documents.SearchAsync("금형 온도는 175 ℃", top: 1);
            Show(found);
            Check("the question is answered", found.Passages[0].Document.Name == "공정/mold-check.docx");
        }
    }

    public async Task Folder()
    {
        Title("server-folder — a collection that follows a folder of the server");

        // Below the repository, because not every Docker sees the folder for temporary files.
        var root = Path.Combine(Options.Repository, "artifacts", $"folders-{Guid.NewGuid().ToString("N")[..8]}");
        var own = Directory.CreateDirectory(Path.Combine(root, "t1")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "t2", "plans"));
        await File.WriteAllTextAsync(Path.Combine(root, "t2", "plans", "secret.txt"), "다른 고객의 계획");
        try
        {
            using var sample = await SampleFolder.ReadableAsync();
            Directory.CreateDirectory(Path.Combine(own, "manuals"));
            foreach (var file in Directory.GetFiles(sample.Path, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(own, "manuals", Path.GetRelativePath(sample.Path, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }

            // As a Mac writes the name: the letters taken apart.
            await File.WriteAllTextAsync(At("설비-점검.txt".Normalize(NormalizationForm.FormD)), "펌프는 석 달마다 점검한다.");
            Directory.CreateSymbolicLink(Path.Combine(own, "way-out"), "../t2/plans");
            Directory.CreateSymbolicLink(At("inside-out"), "../../t2/plans");
            await using var model = MockModelServer.Start();
            await using var server = await StartAsync("folder", Scenarios.RemoteEmbedding(model), new() { Folders = root });
            var key = await server.IssueAsync("t1", "write");
            await server.SendAsync(key, HttpMethod.Put, "/v1/collections/c", "{}");

            Say("Sync, and ask while it runs:");
            model.Delay = TimeSpan.FromMilliseconds(500);
            Show((await SyncAsync("manuals", wait: 0)).Body);
            var folder = await ExplainedAsync();
            Check("a search says that the synchronization is unfinished", folder.GetProperty("is_unfinished").GetBoolean());
            model.Delay = TimeSpan.Zero;
            var done = await server.SendAsync(key, HttpMethod.Get, "/v1/collections/c/folder?wait=60");
            Show(done.Body);
            Check("9 files were added, and the link that leads out of the folder is named as not read", Counts(done) == (9, 0, 0, 0, 0) && (await server.SendAsync(key, HttpMethod.Get, "/v1/collections/c/documents/inside-out/")).Body.Contains("unreadable_folder"));
            Check("the name a Mac wrote is found by the name everybody types", (await server.SendAsync(key, HttpMethod.Get, $"/v1/collections/c/documents/{Escape("설비-점검.txt")}")).Status == 200);

            Say("Sync again:");
            Check("everything is unchanged", Counts(await SyncAsync("manuals")) == (0, 0, 0, 0, 9));

            Say("Edit one file, add one, delete one, rename one:");
            await File.WriteAllTextAsync(At("안전/protective-gear.md"), "# 보호구 착용 안내\n\n에폭시 수지를 다룰 때는 부틸 고무 장갑을 낀다.\n");
            await File.WriteAllTextAsync(At("parking-map.txt"), "전기차 충전 자리는 지하 1층 기둥 B7 옆에 있다.\n");
            File.Delete(At("old-notice.txt"));
            File.Move(At("parking-notice.txt"), At("주차장-안내.txt"));
            var before = Snapshot();
            var synced = await SyncAsync("manuals");
            Show(synced.Json.GetProperty("run").GetRawText());
            Check("added 1, changed 1, renamed 1, removed 1, unchanged 6", Counts(synced) == (1, 1, 1, 1, 6));
            Check("the folder is as it was", Snapshot() == before);
            folder = await ExplainedAsync();
            Show(folder.GetRawText());
            Check("a search says when it was last synced", folder.GetProperty("finished_at").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-2) && !folder.GetProperty("is_unfinished").GetBoolean());

            Say("Name folders outside of one's own:");
            foreach (var name in new[] { "../t2/plans", "manuals/../../t2/plans", "/etc", "way-out" })
            {
                var refused = await SyncAsync(name);
                Show(refused.Json.GetProperty("message").GetString());
                Check($"{name}: refused with rule folder_outside", refused.Rule == "folder_outside");
            }

            Say("The folder is empty, then gone, as when a drive is not connected:");
            Directory.Move(At("."), Path.Combine(root, "elsewhere"));
            Check("gone: refused with rule folder_not_found", (await SyncAsync("manuals")).Rule == "folder_not_found");
            Directory.CreateDirectory(At("."));
            Check("empty: refused with rule folder_empty", (await SyncAsync("manuals")).Rule == "folder_empty");
            Check("every document is still there", (await server.SendAsync(key, HttpMethod.Get, "/v1/collections/c")).Json.GetProperty("documents").GetProperty("documents").GetInt32() == 9);

            string At(string name) => Path.GetFullPath(Path.Combine(own, "manuals", name));

            string Snapshot() => string.Join('\n', Directory.GetFiles(own, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(f => $"{f} {File.GetLastWriteTimeUtc(f).Ticks} {new FileInfo(f).Length}"));

            Task<Answer> SyncAsync(string name, int wait = 60) => server.SendAsync(key, HttpMethod.Post, $"/v1/collections/c/folder/sync?wait={wait}", JsonSerializer.Serialize(new { folder = name }, Plain));

            async Task<JsonElement> ExplainedAsync() => (await server.SendAsync(key, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"오븐"}""")).Json.GetProperty("explanation").GetProperty("folder");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static (int, int, int, int, int) Counts(Answer answer)
        {
            var run = answer.Json.GetProperty("run");
            int Of(string name) => run.TryGetProperty(name, out var number) ? number.GetInt32() : -1;
            return (Of("added"), Of("changed"), Of("renamed"), Of("removed"), Of("unchanged"));
        }
    }

    /// <summary>A server whose store is a PostgreSQL container that the scenario may stop.</summary>
    private static async Task<ServerContainer> OnDatabaseAsync(string database, string embedding)
    {
        var port = ServerContainer.FreePort();
        await Docker.RunAsync("run", "--detach", "--name", database, "--publish", $"127.0.0.1:{port}:5432", "--env", "POSTGRES_PASSWORD=quickstart", "pgvector/pgvector:pg17");
        for (var i = 0; i < 100 && (await Docker.TryAsync("exec", database, "psql", "-h", "127.0.0.1", "-U", "postgres", "-c", "SELECT 1")).Code != 0; i++) await Task.Delay(300);
        return await ServerContainer.StartAsync($"Store=postgres; Host=127.0.0.1; Port={port}; Database=postgres; Username=postgres; Password=quickstart; Timeout=5; Command Timeout=5; {embedding}");
    }
}
