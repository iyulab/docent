using System.Diagnostics;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>What a program does with docent: open with a connection string, declare a collection, put, search.</summary>
internal sealed class Scenarios(Options options)
{
    private const string SentAnchor = """{"kind":"time","start":723,"end":2461}""";

    private static readonly DocentRecord Budget = new("m-0412", "3분기 예산 검토는 다음 주로 미루고 먼저 인건비 항목을 확인한다.")
    {
        Attributes = { ["speaker"] = "김대리", ["held_at"] = "2026-04-12T09:00:00+09:00", ["tags"] = new[] { "예산", "분기" } },
        Anchor = Anchor.Parse(SentAnchor),
    };

    private static readonly DocentRecord Draft = new("m-0388", "예산 초안을 정리한 결과를 공유했다.")
    {
        Attributes = { ["speaker"] = "이과장", ["held_at"] = "2026-03-30T05:00:00Z", ["tags"] = new[] { "예산" } },
        Anchor = Anchor.Page(7),
    };

    private static readonly DocentRecord Lunch = new("m-0395", "점심은 구내식당에서 먹기로 했다.")
    {
        Attributes = { ["speaker"] = "김대리", ["held_at"] = "2026-04-02T03:00:00Z", ["tags"] = new[] { "총무" } },
    };

    public async Task PutFind()
    {
        Title("put-find — store three records and find one, with its anchor");
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        await PutFind(docent);
    }

    public async Task Revise()
    {
        Title("revise — the same ID replaces, the same content does not");
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var meetings = await FreshMeetings(docent.Collections);
        await meetings.PutAsync([Budget, Draft, Lunch]);

        Say("Put m-0412 again with another text:");
        var revised = Budget with { Text = "워크숍 장소를 제주로 정하고 항공권을 예약한다." };
        var put = await meetings.PutAsync(revised);
        Show(put);
        Check("replaced, version 2, searchable", put is { Outcome: PutOutcome.Replaced, Version: 2, Index: IndexState.Current });

        Say("Search «제주 항공권»:");
        var found = await meetings.SearchAsync("제주 항공권", top: 1);
        Show(found);
        Check("m-0412 comes first, at version 2, with the new text", found.Hits is [{ Id: "m-0412", Version: 2 } hit] && hit.Text == revised.Text);

        Say("Put the same content once more:");
        put = await meetings.PutAsync(revised);
        Show(put);
        Check("unchanged, still version 2", put is { Outcome: PutOutcome.Unchanged, Version: 2 });

        Say("Put the same text under another ID, and search again:");
        Show(await meetings.PutAsync(revised with { Id = "m-0413" }));
        found = await meetings.SearchAsync("제주 항공권", top: 2);
        Show(found);
        Check("both records are found, each on its own", found.Hits.Select(h => h.Id).Order().SequenceEqual(["m-0412", "m-0413"]));
    }

    public async Task FilterReject()
    {
        Title("filter-reject — attributes filter exactly; what is not declared is refused");
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var meetings = await FreshMeetings(docent.Collections);
        await meetings.PutAsync([Budget, Draft, Lunch]);

        Say("Where speaker = 김대리:");
        var found = await meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["speaker"] = "김대리" });
        Show(found);
        Check("only the records of 김대리", found.Hits.Select(h => h.Id).Order().SequenceEqual(["m-0395", "m-0412"]));

        Say("Where tags has both 예산 and 분기:");
        found = await meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["tags"] = new[] { "예산", "분기" } });
        Show(found);
        Check("only m-0412, which has both", found.Hits.Select(h => h.Id).SequenceEqual(["m-0412"]));

        foreach (var written in new[] { "2026-04-12T09:00:00+09:00", "2026-04-12T00:00:00Z" })
        {
            Say($"Where held_at = {written}:");
            found = await meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["held_at"] = written });
            Show(found);
            Check("m-0412: the same instant, however it is written", found.Hits.Select(h => h.Id).SequenceEqual(["m-0412"]));
        }

        Say("Where room = 3층, which the collection does not declare:");
        var refusal = await Refused("unknown_attribute", () => meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["room"] = "3층" }));
        Check("the refusal names room", refusal?.Subject == "room");

        Say("Put a batch whose second record has a date without an offset:");
        var ambiguous = new DocentRecord("m-0501", "다음 회의 일정을 정한다.") { Attributes = { ["held_at"] = "2026-04-12T09:00:00" } };
        refusal = await Refused("date_without_offset", () => meetings.PutAsync([new DocentRecord("m-0500", "첫째 레코드는 멀쩡하다."), ambiguous]));
        Check("the refusal says which record: index 1", refusal?.Index == 1);

        Say("Put a batch whose third record has an undeclared attribute:");
        var undeclared = new DocentRecord("m-0502", "회의실을 옮긴다.") { Attributes = { ["room"] = "3층" } };
        refusal = await Refused("unknown_attribute", () => meetings.PutAsync([new DocentRecord("m-0500", "첫째 레코드는 멀쩡하다."), new DocentRecord("m-0501", "둘째도 멀쩡하다."), undeclared]));
        Check("the refusal says which record: index 2", refusal?.Index == 2);
        Check("nothing of the refused batches was stored", await meetings.GetAsync("m-0500") is null && await meetings.GetAsync("m-0501") is null);
    }

    public async Task IsolateDelete()
    {
        Title("isolate-delete — tenants do not see each other; what is deleted stays deleted");
        await using var one = await DocentClient.OpenAsync(await options.Place.ForTenantAsync("t1"));
        await using var other = await DocentClient.OpenAsync(await options.Place.ForTenantAsync("t2"));
        var t1 = one.Namespace("t1");
        var t2 = other.Namespace("t2");
        var first = await FreshMeetings(t1);
        var second = await FreshMeetings(t2);
        await first.PutAsync(Budget);
        await second.PutAsync(Budget with { Text = "예산 검토를 마치고 계약서에 서명한다." });

        Say("The same query in tenant t1, then in t2:");
        var mine = await first.SearchAsync("예산 검토");
        var theirs = await second.SearchAsync("예산 검토");
        Show(mine);
        Show(theirs);
        Check("each tenant finds its own text only", mine.Hits is [var a] && a.Text == Budget.Text && theirs.Hits is [var b] && b.Text.Contains("계약서"));

        Say("Delete t1's collection without confirming its name:");
        await Refused("confirmation_required", () => t1.DeleteAsync("meetings"));
        Check("t1's record is still there", await first.GetAsync("m-0412") is not null);

        Say("Delete it with the name confirmed, and create it again:");
        await t1.DeleteAsync("meetings", confirm: "meetings");
        Check("t1 has no collections", (await t1.ListAsync()).Count == 0);
        first = await Meetings(t1);
        var again = await first.SearchAsync("예산 검토");
        Show(again);
        Check("t1's new collection is empty: no old record comes back", again.Explanation.EmptyReason == EmptyReason.EmptyCollection);
        Check("t2 still has its record", (await second.SearchAsync("예산 검토")).Hits is [{ Id: "m-0412" }]);

        Say("Delete t2's record m-0412:");
        Check("deleted", await second.DeleteAsync("m-0412"));
        var gone = await second.SearchAsync("예산 검토");
        Show(gone);
        Check("neither found nor readable", gone.Hits.Count == 0 && await second.GetAsync("m-0412") is null);
    }

    public async Task EngineFault()
    {
        Title("engine-fault — a record is safe before it is searchable, and catches up");
        const string refused = "보안 점검";
        await using var server = MockModelServer.Start(refuse: refused);
        await using var docent = await DocentClient.OpenAsync(await options.Place.BesideAsync("fault", RemoteEmbedding(server)));
        var meetings = await FreshMeetings(docent.Collections);
        await meetings.PutAsync([Budget, Draft, Lunch]);

        Say($"The embedding server refuses texts with «{refused}». Put a new record with it, beside a harmless one:");
        var fresh = new DocentRecord("m-0600", "보안 점검 결과를 다음 회의에서 다룬다.");
        var puts = await meetings.PutAsync([fresh, new DocentRecord("m-0601", "주차장 공사는 금요일에 끝난다.")]);
        foreach (var put in puts) Show(put);
        Check("m-0600 is stored, not searchable yet, retryable", puts[0] is { Outcome: PutOutcome.Created, Index: IndexState.NotIndexed, IsRetryable: true });
        Check("the other record of the batch is searchable", puts[1].Index == IndexState.Current);
        Check("m-0600 can be read by its ID", (await meetings.GetAsync("m-0600"))?.Text == fresh.Text);

        Say("Put m-0412 again with a text the server refuses:");
        var revised = Budget with { Text = "3분기 예산 검토에 보안 점검 비용을 더한다." };
        var edited = await meetings.PutAsync(revised);
        Show(edited);
        Check("replaced, version 2, index lagging", edited is { Outcome: PutOutcome.Replaced, Version: 2, Index: IndexState.Lagging });

        Say("Search «예산 검토» meanwhile:");
        var found = await meetings.SearchAsync("예산 검토", top: 2);
        Show(found);
        Check("m-0412 is still found, with its new text, marked as lagging", found.Hits.Any(h => h.Id == "m-0412" && h.Text == revised.Text && h.Version == 2 && h.IsLagging));
        Show(await meetings.SyncStatusAsync());

        Say("The server recovers. Put the same two records again:");
        server.Refuse = null;
        puts = await meetings.PutAsync([fresh, revised]);
        foreach (var put in puts) Show(put);
        Check("versions stay 1 and 2, both searchable", puts.Select(p => (p.Version, p.Outcome, p.Index)).SequenceEqual([(1, PutOutcome.Unchanged, IndexState.Current), (2, PutOutcome.Unchanged, IndexState.Current)]));
        found = await meetings.SearchAsync("보안 점검", top: 2);
        Show(found);
        Check("both are found by the new text, none lagging", found.Hits.Select(h => h.Id).Order().SequenceEqual(["m-0412", "m-0600"]) && found.Hits.All(h => !h.IsLagging));
        var status = await meetings.SyncStatusAsync();
        Show(status);
        Check("0 records lag", status.LaggingRecords == 0);
    }

    public async Task TwoProcesses()
    {
        Title("two-processes — a reader that knows only the connection string follows a writer");
        using (var writer = Child("writer", "--step"))
        {
            await writer.Until("waiting");
            using var reader = Child("reader", "--step");
            await reader.Until("waiting");
            writer.Go();
            await writer.Finish();
            reader.Go();
            var seen = await reader.Finish();
            Check("the reader showed the collection, its attributes and the embedding space", new[] { "meetings ·", "tags (string, multi)", "embedding space:" }.All(seen.Contains));
            Check("right after the writer's third version, the reader's search shows version 3", seen.Contains("now: m-0412 (v3)", StringComparison.Ordinal));
        }

        Say("Two writers, in two processes, revise m-0412 at the same time, 15 times each:");
        using (var a = Child("rewriter", "--name", "A", "--step"))
        using (var b = Child("rewriter", "--name", "B", "--step"))
        {
            await Task.WhenAll(a.Until("waiting"), b.Until("waiting"));
            a.Go();
            b.Go();
            await Task.WhenAll(a.Finish(), b.Finish());
        }

        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var meetings = await docent.Collections.GetAsync("meetings");
        var record = (await meetings.GetAsync("m-0412"))!;
        Show($"stored: m-0412 v{record.Version} · index: {record.Index} — {record.Text}");
        Show(await meetings.SyncStatusAsync());
        Check("every write counted: version 3 + 30 = 33", record.Version == 33);
        Check("the index holds exactly the stored version", record.Index == IndexState.Current);
        var found = await meetings.SearchAsync(record.Text, top: 1);
        Show(found);
        Check("the search shows that version", found.Hits is [{ Id: "m-0412", Version: 33, IsLagging: false }]);
    }

    /// <summary>Declares the collection and revises one record twice.</summary>
    public async Task Writer()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var meetings = await FreshMeetings(docent.Collections);
        await meetings.PutAsync([Budget, Draft, Lunch]);
        Show(await meetings.PutAsync(Budget with { Text = "3분기 예산 검토는 목요일에 한다." }));
        if (options.Step)
        {
            Show("waiting");
            Console.ReadLine();
        }
        else
        {
            Show("writing version 3 in 10 seconds — start the reader in another terminal");
            await Task.Delay(TimeSpan.FromSeconds(10));
        }

        Show(await meetings.PutAsync(Budget with { Text = "3분기 예산 검토는 금요일 오후로 확정했다." }));
    }

    /// <summary>Nothing here says what the collection looks like or which model made its vectors.</summary>
    public async Task Reader()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        for (var wait = 0; (await docent.Collections.ListAsync()).All(c => c.Name != "meetings") && wait < 30; wait++) await Task.Delay(1000);
        Show(await docent.DescribeAsync());
        var meetings = await docent.Collections.GetAsync("meetings");
        var before = await Find();
        Show($"before: {before}");
        if (options.Step)
        {
            Show("waiting");
            Console.ReadLine();
            Show($"now: {await Find()}");
            return;
        }

        var shown = before?.Version;
        for (var watch = Stopwatch.StartNew(); (shown ?? 0) < 3 && watch.Elapsed < TimeSpan.FromSeconds(60); await Task.Delay(100))
        {
            if (await Find() is not { } now || now.Version == shown) continue;
            shown = now.Version;
            Show($"now: {now}");
        }

        async Task<SearchHit?> Find() => (await meetings.SearchAsync("예산 검토", top: 3)).Hits.FirstOrDefault(h => h.Id == "m-0412");
    }

    public async Task Rewriter()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var meetings = await docent.Collections.GetAsync("meetings");
        var versions = new List<long>();
        if (options.Step)
        {
            await meetings.SearchAsync("예산", top: 1);
            Show("waiting");
            Console.ReadLine();
        }

        for (var i = 1; i <= 15; i++)
        {
            var put = await meetings.PutAsync(Budget with { Text = $"예산 검토 회의록을 {options.Name} 작성자가 {i}번째로 고쳤다." });
            versions.Add(put.Version);
        }

        Show($"writer {options.Name} wrote versions {string.Join(" ", versions)}");
    }

    public async Task Misconfigured()
    {
        Title("misconfigured — a wrong connection string stops at opening, by name");

        Say("A new instance, with no embedding named:");
        var bare = options.Beside("bare", "");
        var refusal = await Refused("missing_connection_item", () => DocentClient.OpenAsync(bare));
        Check("the refusal names the item Embedding", refusal?.Subject == "Embedding");

        Say("A new instance, with a local model that is not there:");
        refusal = await Refused("embedding_model_not_found", () => DocentClient.OpenAsync(options.Beside("bare", "Embedding=local; Model=./no-such-model")));
        Check("the refusal names the item Model", refusal?.Subject == "Model");
        if (Options.FolderOf(bare) is { } folder) Check("no instance was left behind", !Directory.Exists(folder));

        Say("An instance that exists, with another embedding model:");
        EmbeddingSpace space;
        await using (var docent = await DocentClient.OpenAsync(options.Place.Connection)) space = docent.EmbeddingSpace;
        refusal = await Refused("embedding_space_mismatch", () => DocentClient.OpenAsync(options.With("Embedding=openai; Embedding Endpoint=http://localhost:8080/v1; Model=another-model; Dimensions=1024")));
        Check("the refusal shows both spaces", refusal is not null && refusal.Message.Contains(space.ToString()) && refusal.Message.Contains("another-model"));
    }

    public async Task OpenAi()
    {
        Title("openai — the same program, with an OpenAI-compatible embedding server");
        const string key = "sk-quickstart-secret-0123456789";
        var server = MockModelServer.Start();
        var connection = options.Beside("openai", $"{RemoteEmbedding(server)}; Embedding Key={key}");
        var printed = new List<string>();
        await using (var docent = await DocentClient.OpenAsync(connection))
        {
            await PutFind(docent);
            Check("the server got the key", server.LastAuthorization == $"Bearer {key}");
            var description = (await docent.DescribeAsync()).ToString();
            printed.Add(description);
            Say("The instance describes itself:");
            Show(description);
            Check("its space is openai-compatible, with the model and its dimensions", description.Contains($"openai-compatible {MockModelServer.Model} · {MockModelServer.Dimensions} dims"));

            Say("The server goes down. Put a record:");
            await server.DisposeAsync();
            var meetings = await docent.Collections.GetAsync("meetings");
            var put = await meetings.PutAsync(new DocentRecord("m-0700", "예산 검토 결과를 게시한다."));
            printed.Add(put.ToString());
            Show(put);
            Check("stored, not searchable yet, retryable", put is { Outcome: PutOutcome.Created, Index: IndexState.NotIndexed, IsRetryable: true });

            Say("Search while it is down:");
            var refusal = await Refused("embedding_unavailable", () => meetings.SearchAsync("예산 검토"));
            printed.Add(refusal?.ToString() ?? "");
            Check("unavailable, worth retrying: no quiet answer from keywords alone", refusal is { Kind: DocentErrorKind.Unavailable, IsRetryable: true });
        }

        Say("Look for the key:");
        Check("not in the description, the result or the error", printed.All(p => !p.Contains(key)));
        if (Options.FolderOf(connection) is { } folder)
        {
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
            Check($"not in the stored instance ({files.Length} files)", files.All(f => File.ReadAllBytes(f).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(key)) < 0));
        }
        else
        {
            Show("The stored instance is searched for the key by the contract tests.");
        }
    }

    public async Task Describe()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        Console.WriteLine(await docent.DescribeAsync());
    }

    private static async Task PutFind(DocentClient docent)
    {
        var meetings = await FreshMeetings(docent.Collections);

        Say("Put three records:");
        foreach (var put in await meetings.PutAsync([Budget, Draft, Lunch])) Show(put);

        Say("Search «예산 검토»:");
        var result = await meetings.SearchAsync("예산 검토", top: 3);
        Show(result);
        var best = result.Hits[0];
        Show($"anchor sent:     {SentAnchor}");
        Show($"anchor returned: {best.Anchor?.Json}");
        Check("m-0412 comes first, at version 1", best is { Id: "m-0412", Version: 1 });
        Check("its anchor is exactly what was sent", best.Anchor?.Json == SentAnchor);
        Check("its text is exactly what was sent", best.Text == Budget.Text);
    }

    private static Task<DocentCollection> Meetings(DocentCollections collections) => collections.EnsureAsync("meetings", c => c
        .Attribute("speaker", AttributeType.String)
        .Attribute("held_at", AttributeType.Date)
        .Attribute("tags", AttributeType.String, multi: true));

    /// <summary>Starts over, so that the sample can run again and again on one instance.</summary>
    private static async Task<DocentCollection> FreshMeetings(DocentCollections collections)
    {
        if ((await collections.ListAsync()).Any(c => c.Name == "meetings")) await collections.DeleteAsync("meetings", confirm: "meetings");
        return await Meetings(collections);
    }

    internal static string RemoteEmbedding(MockModelServer server) =>
        $"Embedding=openai; Embedding Endpoint={server.Endpoint}; Model={MockModelServer.Model}; Dimensions={MockModelServer.Dimensions}";

    private ChildProcess Child(string command, params string[] more) => new(command, [command, "--connection", options.Place.Connection, .. more]);
}
