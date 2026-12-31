using System.Text;
using Docent.Core;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteDocuments : DocumentContract
{
    private protected override Store Store { get; } = new SqliteStore();

    private protected override Store Fresh() => new SqliteStore();
}

public sealed class PostgresDocuments(PostgresServer server) : DocumentContract
{
    private protected override Store Store { get; } = new PostgresStore(server);

    private protected override Store Fresh() => new PostgresStore(server);
}

public sealed class RemoteSqliteDocuments : DocumentContract
{
    private protected override Store Store { get; } = new RemoteStore(new SqliteStore());

    private protected override Store Fresh() => new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresDocuments(PostgresServer server) : DocumentContract
{
    private protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));

    private protected override Store Fresh() => new RemoteStore(new PostgresStore(server));
}

/// <summary>What documents and folders promise, whatever the store, inside the process and behind a server.</summary>
public abstract class DocumentContract : IAsyncLifetime
{
    private readonly TemporaryFolder _folder = new();
    private DocentClient _docent = null!;
    private DocentCollection _manuals = null!;

    private protected abstract Store Store { get; }

    /// <summary>Another instance, for a test that needs its own embedding server.</summary>
    private protected abstract Store Fresh();

    private DocentDocuments Documents => _manuals.Documents;

    public async ValueTask InitializeAsync()
    {
        _docent = await Store.OpenAsync();
        _manuals = await _docent.Collections.EnsureAsync("manuals", c => c.Attribute("team", AttributeType.String));
    }

    public async ValueTask DisposeAsync()
    {
        await _docent.DisposeAsync();
        await Store.DisposeAsync();
        _folder.Dispose();
    }

    [Fact]
    public async Task A_passage_is_found_by_the_title_above_it_and_quoted_without_it()
    {
        string[] weeks = ["첫째 주", "둘째 주", "셋째 주", "넷째 주"];
        foreach (var (i, week) in weeks.Index())
            await Documents.PutAsync($"보고-{i}.md", Encoding.UTF8.GetBytes($"# 정비 일지 {week}\n\n이 글은 한 주의 일을 적은 것이다.\n\n## 교체한 부품\n\n부품 {i + 1}번을 새것으로 갈았다."));

        var found = await Documents.SearchAsync("둘째 주 교체한 부품", top: 1);

        Assert.Equal(("보고-1.md", "교체한 부품\n부품 2번을 새것으로 갈았다."), (found.Passages[0].Document.Name, found.Passages[0].Text));
        Assert.Equal(["정비 일지 둘째 주", "교체한 부품"], found.Passages[0].Headings);
    }

    [Fact]
    public async Task The_tables_of_a_workbook_are_asked_and_say_what_the_answer_was_made_from()
    {
        const string name = "창고/재고 표.xlsx";
        await Documents.PutAsync(name, Workbook.Write(("재고", [["창고", "수량", "코드"], ["북", "10", "B-12"], ["남", "2.5", "B-13"], ["북", "7", "B-14"], ["동", "", "B-15"], ["북", "1", "B-16"], ["합계", "20.5", ""]]), ("메모", [["이름", "말"], ["가", "나"]])));

        var listed = await Documents.ListTablesAsync(name);
        Assert.Equal((name, true), (listed.Document.Name, listed.Document.IsReadable));
        Assert.Equal([("재고", "재고", 6, 0), ("메모", "메모", 1, 0)], listed.Tables.Select(t => (t.Name, t.Sheet, t.RowCount, t.ColumnsLeftOut)));
        Assert.Equal([new("창고", "A", TableColumnKind.Text), new("수량", "B", TableColumnKind.Number), new("코드", "C", TableColumnKind.Text)], listed.Tables[0].Columns);

        var sum = await Documents.QueryTablesAsync(name, "SELECT sum(수량) AS n, NULL AS 빈칸 FROM 재고 WHERE 창고 = '북'");
        Assert.Equal((name, false), (sum.Document.Name, sum.IsMore));
        Assert.Equal(["n", "빈칸"], sum.Columns);
        Assert.Equal(["18", null], Assert.Single(sum.Rows));
        var from = Assert.Single(sum.MadeFrom);
        Assert.Equal([new(2, 2), new(4, 4), new(6, 6)], from.Rows!);
        Assert.Equal("sheet 재고, 창고 (A), 수량 (B), 3 rows: 2, 4, 6", from.ToString());
        Assert.Empty(sum.TotalRows);

        var all = await Documents.QueryTablesAsync(name, "SELECT sum(수량) FROM 재고");
        Assert.Equal([7], all.TotalRows);
        Assert.Equal("sheet 재고, 수량 (B), 6 rows: 2-7", all.MadeFrom[0].ToString());
        var joined = Assert.Single((await Documents.QueryTablesAsync(name, "WITH x AS (SELECT 수량 FROM 재고) SELECT max(수량) FROM x")).MadeFrom);
        Assert.Equal((null, null), (joined.Rows, joined.RowCount));
    }

    [Fact]
    public async Task Tables_that_cannot_be_asked_say_why()
    {
        await Documents.PutAsync("재고.xlsx", Workbook.Write(("재고", [["창고", "수량"], ["북", "10"]])));
        await Documents.PutAsync("글.txt", Encoding.UTF8.GetBytes("창고에 볼트가 있다."));
        await Documents.PutAsync("깨짐.xlsx", Encoding.UTF8.GetBytes("엑셀이 아닌 것"));

        await RefusedAsync(DocentErrorKind.NotFound, "document_not_found", () => Documents.ListTablesAsync("없음.xlsx"));
        await RefusedAsync(DocentErrorKind.Conflict, "no_tables", () => Documents.ListTablesAsync("글.txt"));
        await RefusedAsync(DocentErrorKind.Conflict, "no_tables", () => Documents.QueryTablesAsync("글.txt", "SELECT 1"));
        await RefusedAsync(DocentErrorKind.Conflict, "document_not_readable", () => Documents.ListTablesAsync("깨짐.xlsx"));
        Assert.Contains("무게", (await RefusedAsync(DocentErrorKind.InvalidInput, "invalid_sql", () => Documents.QueryTablesAsync("재고.xlsx", "SELECT sum(\"무게\") FROM 재고"))).Message);
        await RefusedAsync(DocentErrorKind.InvalidInput, "only_select", () => Documents.QueryTablesAsync("재고.xlsx", "DELETE FROM 재고"));
        await RefusedAsync(DocentErrorKind.InvalidInput, "only_select", () => Documents.QueryTablesAsync("재고.xlsx", " "));
        await RefusedAsync(DocentErrorKind.InvalidInput, "too_large", () => Documents.QueryTablesAsync("재고.xlsx", "SELECT 1 --" + new string('x', 20_000)));

        await _docent.Collections.DeleteAsync("manuals", "manuals");
        await RefusedAsync(DocentErrorKind.NotFound, "collection_not_found", () => Documents.ListTablesAsync("재고.xlsx"));

        static async Task<DocentException> RefusedAsync(DocentErrorKind kind, string rule, Func<Task> call)
        {
            var refusal = await Assert.ThrowsAsync<DocentException>(call);
            Assert.Equal((kind, rule), (refusal.Kind, refusal.Rule));
            return refusal;
        }
    }

    [Fact]
    public async Task What_a_merged_cell_covers_is_told_with_the_passage()
    {
        await Documents.PutAsync("quarter.docx", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "documents", "merged-cells.docx")));

        var passage = (await Documents.SearchAsync("Logistics January", top: 1)).Passages[0];

        Assert.Equal("Team | Quarter 1 |  |\n| January | February | March\nLogistics | 12 | 15 | 9\n| 3 | 4 | 5", passage.Text);
        Assert.Equal([new(1, 3, "Quarter 1", false), new(1, 4, "Quarter 1", false), new(2, 1, "Team", true), new(4, 1, "Logistics", true)], passage.CoveredCells);
        Assert.Equal(passage.CoveredCells, (await Documents.ReadAsync(passage.Location))!.Passage.CoveredCells);
    }

    [Fact]
    public async Task What_may_go_on_from_the_page_before_is_told_with_the_passage_and_is_not_said_to_be_covered()
    {
        await Documents.PutAsync("checks.pdf", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "documents", "table-over-pages.pdf")));

        var passages = (await Documents.SearchAsync("가마 17", top: 20)).Passages;
        var over = passages.Single(p => p.Text.Contains("가마 17 "));

        Assert.Equal((2, "| 가마 17 | 매일"), (over.Page, over.Text.Split('\n')[1]));
        Assert.Equal([new(2, 1, "가열실"), new(3, 1, "가열실"), new(4, 1, "가열실"), new(5, 1, "가열실")], over.MaybeContinuedCells);
        Assert.Empty(over.CoveredCells);
        Assert.Equal(over.MaybeContinuedCells, (await Documents.ReadAsync(over.Location))!.Passage.MaybeContinuedCells);
        Assert.All(passages.Where(p => p.Page != 2), p => Assert.Empty(p.MaybeContinuedCells)); // the third page has a line of its own above its table
    }

    [Fact]
    public async Task Every_format_is_found_with_its_place()
    {
        var synced = await Documents.SyncFolderAsync(SampleDocuments.Readable);

        Assert.Equal((7, 7), (synced.Added, synced.Counts.Searchable));
        Assert.Empty(synced.NotCovered);
        foreach (var (question, name, place) in new[]
                 {
                     ("경화 오븐 온도 4시간 유지", "공정/oven-manual.pdf", "page 2, 경화 오븐 작업 표준 > 2. 경화"),
                     ("국내 출장 숙박비 하룻밤 한도", "인사/travel-cost.doc", "출장비 지급 기준 > 숙박비"),
                 })
        {
            var found = await Documents.SearchAsync(question, top: 1);
            Assert.Equal(name, found.Passages[0].Document.Name);
            Assert.StartsWith(place, found.Passages[0].Place);
        }
    }

    [Fact]
    public async Task A_passage_is_a_slice_of_the_kept_text()
    {
        await Documents.SyncFolderAsync(SampleDocuments.Readable);

        foreach (var info in await Documents.ListAsync())
        {
            var document = (await Documents.GetAsync(info.Name))!;
            Assert.Equal(info.Passages, document.Passages.Count);
            Assert.All(document.Passages, p => Assert.Equal(document.Text[p.Start..p.End], p.Text));
        }
    }

    [Fact]
    public async Task A_location_reads_the_passage_and_its_neighbours_without_the_file()
    {
        _folder.Write("long.txt", string.Join("\n", Enumerable.Range(1, 200).Select(i => $"{i}번째 기록은 표식{i}번 설비에 관한 것이다.")));
        await Documents.SyncFolderAsync(_folder.Path);
        var all = (await Documents.GetAsync("long.txt"))!;
        File.Delete(_folder.At("long.txt"));

        var location = PassageLocation.Parse(all.Passages[2].Location.ToString());
        var window = await Documents.ReadAsync(location, before: 1, after: 1);

        Assert.Equal(all.Passages[2].Text, window.Passage.Text);
        Assert.Equal(all.Passages.Skip(1).Take(3).Select(p => p.Text), window.Passages.Select(p => p.Text));
        Assert.Equal(all.Text[all.Passages[1].Start..all.Passages[3].End], window.Text);
        Assert.Equal((0, 2), ((await Documents.ReadAsync(all.Passages[0].Location, 5, 1)).Position, (await Documents.ReadAsync(all.Passages[0].Location, 5, 1)).Passages.Count));
        await RefusedAsync("invalid_location", () => Task.FromResult(PassageLocation.Parse("chunk-7")));
    }

    [Fact]
    public async Task An_unchanged_folder_costs_nothing()
    {
        _folder.Write("a.txt", "첫째 문서");
        _folder.Write("b/c.txt", "둘째 문서");
        _folder.Write("b/table.xlsx", "읽지 못하는 것");
        await Documents.SyncFolderAsync(_folder.Path);

        var again = await Documents.SyncFolderAsync(_folder.Path);

        Assert.Equal((3, 0, 0), (again.Unchanged, again.FilesRead, again.PassagesEmbedded));
        Assert.Equal(1, (await Documents.GetAsync("a.txt"))!.Info.Version);
    }

    [Fact]
    public async Task Changes_are_followed_one_by_one()
    {
        foreach (var name in new[] { "same", "edited", "deleted", "renamed", "touched" }) _folder.Write($"{name}.txt", $"{name} 문서의 옛글");
        await Documents.SyncFolderAsync(_folder.Path);
        var before = (await Documents.GetAsync("renamed.txt"))!;

        _folder.Write("edited.txt", "새로 고친 말");
        _folder.Write("added.txt", "더해진 말");
        File.Delete(_folder.At("deleted.txt"));
        File.Move(_folder.At("renamed.txt"), _folder.At("moved.txt"));
        _folder.Age("touched.txt");
        var synced = await Documents.SyncFolderAsync(_folder.Path);

        Assert.Equal((1, 1, 1, 1, 2), (synced.Added, synced.Changed, synced.Renamed, synced.Removed, synced.Unchanged));
        Assert.Equal((4, 2), (synced.FilesRead, synced.PassagesEmbedded));
        Assert.Equal("renamed.txt", synced.Changes.Single(c => c.Outcome == DocumentOutcome.Renamed).RenamedFrom);
        Assert.Equal(["added.txt", "edited.txt", "moved.txt", "same.txt", "touched.txt"], (await Documents.SearchAsync("문서의 옛글", 50)).Passages.Select(p => p.Document.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain((await Documents.SearchAsync("edited 옛글", 50)).Passages, p => p.Text.Contains("edited"));
        Assert.Equal("moved.txt", (await Documents.ReadAsync(before.Passages[0].Location)).Passage.Document.Name);
    }

    [Fact]
    public async Task A_file_set_back_in_time_is_caught_by_comparing_contents()
    {
        _folder.Write("a.txt", "가나다");
        await Documents.SyncFolderAsync(_folder.Path);
        var time = File.GetLastWriteTimeUtc(_folder.At("a.txt"));
        File.WriteAllText(_folder.At("a.txt"), "라마바");
        File.SetLastWriteTimeUtc(_folder.At("a.txt"), time);

        Assert.Equal(1, (await Documents.SyncFolderAsync(_folder.Path, new FolderSyncOptions { CompareContents = true })).Changed);
        Assert.Equal("라마바", (await Documents.GetAsync("a.txt"))!.Text);
    }

    [Fact]
    public async Task A_file_written_just_now_is_not_taken_for_unchanged()
    {
        for (var i = 0; i < 20; i++)
        {
            File.WriteAllText(_folder.At("a.txt"), $"글 {i:00}");
            await Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal($"글 {i:00}", (await Documents.GetAsync("a.txt"))!.Text);
        }
    }

    [Fact]
    public async Task What_cannot_be_read_is_told_with_every_search()
    {
        await Documents.SyncFolderAsync(SampleDocuments.Unreadable);

        var found = await Documents.SearchAsync("아무 말");
        Assert.Equal(7, found.Explanation.NotCoveredCount);
        Assert.Equal(["blank.docx no_text", "contract.pdf encrypted", "empty.txt empty", "half-scanned.pdf partial", "line-scan.pdf no_text", "old-report.docx damaged", "price-list.html unsupported"],
            found.Explanation.NotCovered.Select(d => $"{d.Name} {d.Reason}"));
        Assert.Contains("contract.pdf (encrypted)", found.Explanation.ToString());
        Assert.Equal(string.Join('\n', [.. found.Hits.Select(h => h.ToString()), found.Explanation.ToString()]), found.ToString());
        Assert.Equal("half-scanned.pdf", (await Documents.SearchAsync("gasket 2000 hours", 1)).Passages[0].Document.Name);

        var none = await Documents.SearchAsync("아무 말", where: new Dictionary<string, object> { ["team"] = "없음" });
        Assert.Equal((0, 7), (none.Passages.Count, none.Explanation.NotCoveredCount));
    }

    [Fact]
    public async Task A_document_that_breaks_stops_answering()
    {
        _folder.Write("a.txt", "금형 온도는 175도");
        await Documents.SyncFolderAsync(_folder.Path);
        File.WriteAllBytes(_folder.At("a.txt"), [1, 0, 2, 0, 3]);

        var synced = await Documents.SyncFolderAsync(_folder.Path);

        Assert.Equal((1, "damaged"), (synced.Changed, Assert.Single(synced.NotCovered).Reason));
        var found = await Documents.SearchAsync("금형 온도");
        Assert.Empty(found.Passages);
        Assert.Equal("", (await Documents.GetAsync("a.txt"))!.Text);
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_is_told_from_a_folder_that_cannot()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        _folder.Write("known.txt", "금형 온도는 175도");
        await Documents.SyncFolderAsync(_folder.Path);
        _folder.Write("known.txt", "금형 온도는 이제 180도"); // One that did not change is not opened, so nobody would know.
        _folder.Write("new.txt", "처음 보는 문서");
        foreach (var name in new[] { "known.txt", "new.txt" }) File.SetUnixFileMode(_folder.At(name), UnixFileMode.None);

        var closed = await Documents.SyncFolderAsync(_folder.Path);

        Assert.Equal(["known.txt unreadable_file", "new.txt unreadable_file"], closed.NotCovered.Select(d => $"{d.Name} {d.Reason}"));
        Assert.Empty((await Documents.SearchAsync("금형 온도")).Passages);
        foreach (var name in new[] { "known.txt", "new.txt" }) File.SetUnixFileMode(_folder.At(name), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal((0, 2), ((await Documents.SyncFolderAsync(_folder.Path)).NotCovered.Count, (await Documents.ListAsync()).Count(d => d.IsReadable)));
    }

    [Fact]
    public async Task A_file_too_large_to_read_is_named_without_reading_it()
    {
        _folder.Write("small.txt", "금형 온도는 175도");
        using (var large = File.Create(_folder.At("large.txt"))) large.SetLength(1L << 31);

        var synced = await Documents.SyncFolderAsync(_folder.Path);

        Assert.Equal("large.txt too_large", Assert.Single(synced.NotCovered) is var d ? $"{d.Name} {d.Reason}" : "");
        Assert.Equal((1, 1), (synced.FilesRead, synced.Counts.Searchable));
    }

    [Fact]
    public async Task A_closed_folder_withholds_what_is_in_it_and_gives_it_back()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        _folder.Write("open.txt", "열린 문서");
        _folder.Write("in/secret.txt", "닫힌 문서의 금형 온도");
        await Documents.SyncFolderAsync(_folder.Path);
        File.SetUnixFileMode(_folder.At("in"), UnixFileMode.None);
        try
        {
            var closed = await Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal(0, closed.Removed);
            Assert.Equal(["in/ unreadable_folder", "in/secret.txt unreadable_folder"], closed.NotCovered.Select(d => $"{d.Name} {d.Reason}"));
            Assert.Equal(["open.txt"], (await Documents.SearchAsync("금형 온도 문서")).Passages.Select(p => p.Document.Name));
            Assert.Equal(1, (await Documents.SyncFolderAsync(_folder.Path)).Counts.Searchable);
        }
        finally
        {
            File.SetUnixFileMode(_folder.At("in"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var opened = await Documents.SyncFolderAsync(_folder.Path);
        Assert.Empty(opened.NotCovered);
        Assert.Equal((2, 0), (opened.Counts.Searchable, opened.PassagesEmbedded));
        Assert.Equal("in/secret.txt", (await Documents.SearchAsync("금형 온도", 1)).Passages[0].Document.Name);
    }

    [Fact]
    public async Task Lock_files_and_hidden_files_are_not_documents()
    {
        _folder.Write("a.txt", "문서");
        _folder.Write("~$a.docx", "잠금");
        _folder.Write(".hidden.txt", "숨김");
        _folder.Write(".git/config.txt", "숨김");

        Assert.Equal(["a.txt"], (await Documents.SyncFolderAsync(_folder.Path)).Changes.Select(c => c.Document.Name));
    }

    [Fact]
    public async Task An_oddly_named_file_stops_nothing_and_is_not_passed_over()
    {
        if (OperatingSystem.IsWindows()) return; // Windows has no such names.
        _folder.Write("a.txt", "첫 문서는 사과");
        _folder.Write("line\nbreak.txt", "둘째 문서는 바나나");
        _folder.Write("in\tner/b.txt", "셋째 문서는 포도");
        _folder.Write(" ", "이름이 빈칸");
        _folder.Write("z.txt", "마지막 문서는 수박");
        using (var pipe = System.Diagnostics.Process.Start("mkfifo", [_folder.At("pipe.txt")])) await pipe.WaitForExitAsync();

        var synced = await Documents.SyncFolderAsync(_folder.Path).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["a.txt", "in\uFFFDner/b.txt", "line\uFFFDbreak.txt", "pipe.txt", "z.txt", "\uFFFD"], synced.Changes.Select(c => c.Document.Name));
        Assert.Equal([("pipe.txt", DocumentReason.Empty), ("\uFFFD", DocumentReason.Unsupported)], synced.NotCovered.Select(d => (d.Name, d.Reason)));
        Assert.Equal((4, false), (synced.Counts.Searchable, synced.Counts.Folder!.IsUnfinished));
        Assert.Equal("line\uFFFDbreak.txt", (await Documents.SearchAsync("바나나", 1)).Passages[0].Document.Name);
        Assert.Equal((6, 0), ((await Documents.SyncFolderAsync(_folder.Path)).Unchanged, (await Documents.SyncFolderAsync(_folder.Path)).FilesRead));
    }

    [Fact]
    public async Task Every_listed_name_can_be_asked_for()
    {
        var synced = await Documents.SyncFolderAsync(SampleDocuments.Unreadable);
        foreach (var listed in await Documents.ListAsync()) Assert.Equal(listed.Name, (await Documents.GetAsync(listed.Name))!.Info.Name);
        Assert.NotEmpty(synced.NotCovered);
        Assert.Null(await Documents.GetAsync("locked/"));
    }

    [Fact]
    public async Task Names_too_long_or_alike_stay_apart()
    {
        Assert.Equal(DocentLimits.MaxDocumentNameLength, Rules.UsableDocumentName(new string('가', 3000) + ".pdf").Length);
        Assert.EndsWith(".pdf", Rules.UsableDocumentName(new string('가', 3000) + ".pdf"));
        Assert.NotEqual(Rules.UsableDocumentName(new string('가', 3000) + "a" + new string('가', 3000)), Rules.UsableDocumentName(new string('가', 3000) + "b" + new string('가', 3000)));
        if (OperatingSystem.IsWindows()) return;
        _folder.Write("x\n.txt", "하나");
        _folder.Write("x\t.txt", "둘");

        Assert.Equal(2, (await Documents.SyncFolderAsync(_folder.Path)).Counts.Searchable);
    }

    [Fact]
    public async Task Attributes_come_from_a_function_and_filter()
    {
        _folder.Write("hr/a.txt", "휴가 규정");
        _folder.Write("line/b.txt", "휴가 규정");
        var byFolder = new FolderSyncOptions { Attributes = (name, _) => new Dictionary<string, object> { ["team"] = name.Split('/')[0] } };
        await _manuals.PutAsync(new DocentRecord("r1", "휴가 기록"));
        await Documents.SyncFolderAsync(_folder.Path, byFolder);

        var found = await Documents.SearchAsync("휴가", where: new Dictionary<string, object> { ["team"] = "hr" });
        Assert.Equal(["hr/a.txt"], found.Passages.Select(p => p.Document.Name));
        Assert.Equal("hr", found.Passages[0].Document.Attributes["team"]);
        var either = await Documents.SearchAsync("휴가", where: new Dictionary<string, object> { ["team"] = new[] { "hr", "line" } });
        Assert.Equal(["hr/a.txt", "line/b.txt"], either.Passages.Select(p => p.Document.Name).Order(StringComparer.Ordinal));

        // Without a function attributes stay; with another one they change without the files being read.
        Assert.Equal(2, (await Documents.SyncFolderAsync(_folder.Path)).Unchanged);
        Assert.Equal("hr", (await Documents.GetAsync("hr/a.txt"))!.Info.Attributes["team"]);
        var changed = await Documents.SyncFolderAsync(_folder.Path, new FolderSyncOptions { Attributes = (_, text) => new Dictionary<string, object> { ["team"] = text[..2] } });
        Assert.Equal((2, 0), (changed.Changed, changed.FilesRead));
        Assert.Equal(2, (await Documents.SearchAsync("휴가", where: new Dictionary<string, object> { ["team"] = "휴가" })).Passages.Count);
        Assert.NotNull(await _manuals.GetAsync("r1"));
        Assert.Equal(["r1"], (await _manuals.SearchAsync("휴가")).Hits.Select(h => h.Id));
    }

    [Fact]
    public async Task A_search_can_be_kept_to_documents_by_name()
    {
        foreach (var name in new[] { "a", "b", "sub/c" }) _folder.Write($"{name}.txt", $"{name} 금형 온도");
        await Documents.SyncFolderAsync(_folder.Path);

        async Task<string[]> Found(params string[] names) =>
            [.. (await Documents.SearchAsync(new SearchRequest("금형 온도") { Among = names })).Passages.Select(p => p.Document.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["a.txt", "sub/c.txt"], await Found("a.txt", "sub/c.txt", "gone.txt"));
        Assert.Empty(await Found("gone.txt"));
        Assert.Equal(EmptyReason.NothingMeetsConditions, (await Documents.SearchAsync(new SearchRequest("금형") { Among = ["gone.txt"] })).Explanation.EmptyReason);
    }

    [Fact]
    public async Task A_refused_attribute_leaves_everything_as_it_was()
    {
        _folder.Write("a.txt", "옛글");
        await Documents.SyncFolderAsync(_folder.Path);
        _folder.Write("a.txt", "새글");
        _folder.Write("b.txt", "더한 글");
        _folder.Write("c.txt", "더한 글");

        var refusal = await RefusedAsync("unknown_attribute", () => Documents.SyncFolderAsync(_folder.Path, new FolderSyncOptions { Attributes = (name, _) => name == "c.txt" ? new Dictionary<string, object> { ["room"] = "3층" } : null }));

        Assert.Equal("room", refusal.Subject);
        Assert.Contains("c.txt", refusal.Message);
        Assert.Equal(["a.txt"], (await Documents.ListAsync()).Select(d => d.Name));
        Assert.Equal("옛글", (await Documents.GetAsync("a.txt"))!.Text);
        Assert.False((await Documents.CountAsync()).Folder!.IsUnfinished);
    }

    [Fact]
    public async Task A_collection_follows_one_folder_until_told_that_it_moved()
    {
        _folder.Write("one/a.txt", "문서");
        _folder.Write("two/a.txt", "문서");
        await Documents.SyncFolderAsync(_folder.At("one"));

        await RefusedAsync("other_folder", () => Documents.SyncFolderAsync(_folder.At("two")));
        await RefusedAsync("folder_not_found", () => Documents.SyncFolderAsync(_folder.At("three")));
        Assert.Equal(1, (await Documents.SyncFolderAsync(_folder.At("two"), new FolderSyncOptions { FolderMoved = true })).Unchanged);
    }

    [Fact]
    public async Task A_folder_that_lost_all_its_files_removes_nothing_until_told_that_they_are_gone()
    {
        _folder.Write("one/a.txt", "문서");
        _folder.Write("one/sub/b.txt", "다른 문서");
        Directory.CreateDirectory(_folder.At("two"));
        await Documents.SyncFolderAsync(_folder.At("one"));
        await Documents.PutAsync("memo.txt", "회의 메모"u8.ToArray());
        File.Delete(_folder.At("one/a.txt"));
        File.Delete(_folder.At("one/sub/b.txt"));

        await RefusedAsync("folder_empty", () => Documents.SyncFolderAsync(_folder.At("one")));
        await RefusedAsync("folder_empty", () => Documents.SyncFolderAsync(_folder.At("two"), new FolderSyncOptions { FolderMoved = true }));
        Assert.Equal(["a.txt", "memo.txt", "sub/b.txt"], (await Documents.ListAsync()).Select(d => d.Name));
        Assert.False((await Documents.CountAsync()).Folder!.IsUnfinished);

        Assert.Equal(2, (await Documents.SyncFolderAsync(_folder.At("one"), new FolderSyncOptions { FolderEmptied = true })).Removed);
        Assert.Equal(["memo.txt"], (await Documents.ListAsync()).Select(d => d.Name));
        Assert.Empty((await Documents.SyncFolderAsync(_folder.At("one"))).Changes);
    }

    [Fact]
    public async Task A_preview_says_what_a_synchronization_then_does_and_changes_nothing()
    {
        foreach (var name in new[] { "same", "edited", "renamed", "touched", "broken", "closed", "in/shut" }) _folder.Write($"{name}.txt", $"{name} 문서의 옛글");
        foreach (var name in new[] { "part/one", "part/two" }) _folder.Write($"{name}.txt", $"{name} 문서의 글");
        _folder.Write("price.zip", "표");
        await Documents.PutAsync("memo.txt", "회의 메모"u8.ToArray());
        await StepAsync();

        Directory.Delete(_folder.At("part"), recursive: true);
        _folder.Write("edited.txt", "새로 고친 말");
        _folder.Write("added.txt", "더해진 말");
        _folder.Write("added.zip", "묶음");
        _folder.Write("broken.txt", "");
        File.Move(_folder.At("renamed.txt"), _folder.At("moved.txt"));
        _folder.Age("touched.txt");
        var preview = await StepAsync();
        Assert.Equal((2, 2, 1, 2), (preview.Added, preview.Changed, preview.Renamed, preview.Removed));
        Assert.Equal(["part/one.txt", "part/two.txt"], preview.Changes.Where(c => c.Outcome == DocumentOutcome.Removed).Select(c => c.Name));
        Assert.Contains("removed 2", preview.ToString());

        if (!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
        {
            _folder.Write("closed.txt", "이제 열 수 없는 말");
            File.SetUnixFileMode(_folder.At("closed.txt"), UnixFileMode.None);
            File.SetUnixFileMode(_folder.At("in"), UnixFileMode.None);
            try
            {
                preview = await StepAsync();
                Assert.Equal((2, 0), (preview.Changed, preview.Removed));
                Assert.Equal(["in/"], preview.ClosedFolders);
                Assert.Equal(0, (await StepAsync()).Changed);
            }
            finally
            {
                File.SetUnixFileMode(_folder.At("in"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(_folder.At("closed.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            await StepAsync();
        }

        async Task<FolderPreview> StepAsync()
        {
            var before = (await Documents.ListAsync()).Select(d => d.ToString()).ToArray();
            var said = await Documents.PreviewFolderAsync(_folder.Path);
            Assert.Equal(before, (await Documents.ListAsync()).Select(d => d.ToString()));
            var done = await Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal(done.Changes.Select(c => (c.Document.Name, c.Outcome, c.RenamedFrom)), said.Changes.Select(c => (c.Name, c.Outcome, c.RenamedFrom)));
            return said;
        }
    }

    [Fact]
    public async Task A_preview_refuses_what_a_synchronization_refuses()
    {
        _folder.Write("one/a.txt", "문서");
        _folder.Write("two/a.txt", "문서");
        await Documents.SyncFolderAsync(_folder.At("one"));
        await RefusedAsync("other_folder", () => Documents.PreviewFolderAsync(_folder.At("two")));
        await RefusedAsync("folder_not_found", () => Documents.PreviewFolderAsync(_folder.At("three")));
        File.Delete(_folder.At("one/a.txt"));
        await RefusedAsync("folder_empty", () => Documents.PreviewFolderAsync(_folder.At("one")));
        Assert.Equal(1, (await Documents.PreviewFolderAsync(_folder.At("one"), new FolderSyncOptions { FolderEmptied = true })).Removed);
    }

    [Fact]
    public async Task One_document_can_be_put_by_name_and_stays_when_a_folder_is_synced()
    {
        var put = await Documents.PutAsync("memo.txt", "회의 메모"u8.ToArray(), new Dictionary<string, object> { ["team"] = "hr" });
        Assert.Equal((DocumentOutcome.Added, IndexState.Current, 1), (put.Outcome, put.Document.Index, put.Document.Passages));
        Assert.Equal(DocumentOutcome.Unchanged, (await Documents.PutAsync("memo.txt", "회의 메모"u8.ToArray(), new Dictionary<string, object> { ["team"] = "hr" })).Outcome);
        Assert.Equal("unsupported", (await Documents.PutAsync("a.zip", [1, 2])).Document.Reason);
        _folder.Write("a.txt", "문서");

        Assert.Equal(0, (await Documents.SyncFolderAsync(_folder.Path)).Removed);
        Assert.Equal("memo.txt", (await Documents.SearchAsync("회의 메모", 1)).Passages[0].Document.Name);
        foreach (var name in new[] { "a/", "..", "a/../b.txt" }) await RefusedAsync("invalid_document_name", () => Documents.PutAsync(name, [1]));
        await RefusedAsync("unknown_attribute", () => Documents.PutAsync("b.txt", "x"u8.ToArray(), new Dictionary<string, object> { ["room"] = "3층" }));
        Assert.True(await Documents.DeleteAsync("memo.txt"));
        Assert.False(await Documents.DeleteAsync("memo.txt"));
        Assert.DoesNotContain((await Documents.SearchAsync("회의 메모")).Passages, p => p.Document.Name == "memo.txt");
    }

    [Fact]
    public async Task A_location_into_a_changed_document_is_refused()
    {
        var old = await Documents.PutAsync("a.txt", "하나"u8.ToArray());
        var location = (await Documents.SearchAsync("하나")).Passages[0].Location;
        await Documents.PutAsync("a.txt", "둘"u8.ToArray());
        await RefusedAsync("location_outdated", () => Documents.ReadAsync(location));
        await Documents.DeleteAsync("a.txt");
        await RefusedAsync("document_not_found", () => Documents.ReadAsync(location));
    }

    [Fact]
    public async Task Two_synchronizations_at_once_end_up_at_the_same()
    {
        for (var i = 0; i < 30; i++) _folder.Write($"{i:00}.txt", $"{i}번 문서의 글");
        _folder.Write("old.txt", "이름이 바뀔 문서");
        await Documents.SyncFolderAsync(_folder.Path);
        for (var i = 0; i < 10; i++) _folder.Write($"{i:00}.txt", $"{i}번 문서의 고친 글");
        File.Move(_folder.At("old.txt"), _folder.At("new.txt"));
        File.Delete(_folder.At("29.txt"));
        await using var other = await Store.OpenAsync();
        var theirs = (await other.Collections.GetAsync("manuals")).Documents;

        var results = await Task.WhenAll(Task.Run(() => Documents.SyncFolderAsync(_folder.Path)), Task.Run(() => theirs.SyncFolderAsync(_folder.Path)));

        Assert.All(results, r => Assert.Null(r.Problem));
        Assert.Equal(Directory.GetFiles(_folder.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal), (await Documents.ListAsync()).Select(d => d.Name));
        var passages = (await Documents.SearchAsync("문서의 글", 100)).Passages;
        Assert.Equal(30, passages.Count);
        Assert.Equal(10, passages.Count(p => p.Text.Contains("고친")));
        var after = await Documents.CountAsync();
        Assert.Equal((30, 0, false), (after.Searchable, after.Lagging, after.Folder!.IsUnfinished));
        Assert.Equal((30, 0), ((await Documents.SyncFolderAsync(_folder.Path)).Unchanged, (await Documents.SyncFolderAsync(_folder.Path)).PassagesEmbedded));
    }

    [Fact]
    public async Task An_interrupted_synchronization_shows_and_the_next_one_finishes_it()
    {
        for (var i = 0; i < 80; i++) _folder.Write($"{i:00}.txt", $"{i}번 문서의 글");
        using var stop = new CancellationTokenSource();

        // A server that takes its time keeps the synchronization going long enough to be stopped halfway; without it
        // eighty small files can be done before anyone looks.
        await using var server = MockModelServer.Start();
        server.Delay = TimeSpan.FromMilliseconds(50);
        await using var store = Fresh();
        await using var docent = await store.OpenAsync(Remote(server));
        var documents = (await docent.Collections.EnsureAsync("manuals")).Documents;
        var running = documents.SyncFolderAsync(_folder.Path, null, stop.Token);
        while ((await documents.CountAsync()).Searchable == 0) await Task.Delay(5);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        server.Delay = TimeSpan.Zero;

        await using (var other = await store.OpenAsync(Remote(server)))
        {
            var info = Assert.Single((await other.DescribeAsync()).Collections);
            Assert.True(info.Documents.Folder!.IsUnfinished);
            Assert.InRange(info.Documents.Searchable, 1, 79);
            Assert.Contains("unfinished", info.ToString());
        }

        var synced = await documents.SyncFolderAsync(_folder.Path);
        Assert.Equal((80, 0, false), (synced.Counts.Searchable, synced.Counts.Lagging, synced.Counts.Folder!.IsUnfinished));
    }

    private static string Remote(MockModelServer server) =>
        $"Embedding=openai;Embedding Endpoint={server.Endpoint};Model={MockModelServer.Model};Dimensions={MockModelServer.Dimensions}";

    [Fact]
    public async Task Deleting_the_collection_takes_its_documents_with_it()
    {
        await Documents.SyncFolderAsync(SampleDocuments.Readable);
        var old = Documents;
        await _docent.Collections.DeleteAsync("manuals", "manuals");
        _manuals = await _docent.Collections.EnsureAsync("manuals");

        Assert.Equal(EmptyReason.EmptyCollection, (await Documents.SearchAsync("오븐 온도")).Explanation.EmptyReason);
        foreach (var use in new Func<Task>[]
                 {
                     () => old.ListAsync(), () => old.CountAsync(), () => old.GetAsync("a.txt"), () => old.DeleteAsync("a.txt"), () => old.SearchAsync("오븐 온도"),
                     () => old.ReadAsync(new PassageLocation("d", 1, 1)), () => old.PutAsync("a.txt", "하나"u8.ToArray()),
                     () => old.PreviewFolderAsync(SampleDocuments.Readable), () => old.SyncFolderAsync(SampleDocuments.Readable),
                 }) await RefusedAsync("collection_not_found", use);
    }

    [Fact]
    public async Task A_synchronization_writes_nothing_into_the_folder()
    {
        _folder.Write("a.txt", "문서");
        _folder.Write("b/c.txt", "문서");
        string State() => string.Join("\n", Directory.GetFileSystemEntries(_folder.Path, "*", SearchOption.AllDirectories).Order().Select(p => $"{p} {File.GetLastWriteTimeUtc(p).Ticks} {(File.Exists(p) ? Convert.ToHexString(File.ReadAllBytes(p)) : "")}"));
        var before = State();

        await Documents.SyncFolderAsync(_folder.Path);
        await Documents.SyncFolderAsync(_folder.Path, new FolderSyncOptions { CompareContents = true });

        Assert.Equal(before, State());
    }

    private static async Task<DocentException> RefusedAsync(string rule, Func<Task> action)
    {
        var refusal = await Assert.ThrowsAsync<DocentException>(action);
        Assert.Equal(rule, refusal.Rule);
        return refusal;
    }
}
