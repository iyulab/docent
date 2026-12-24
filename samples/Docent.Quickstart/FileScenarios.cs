using System.Diagnostics;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>What a program does with files: sync a folder, ask, and follow the answer back into the document.</summary>
internal sealed class FileScenarios(Options options)
{
    public async Task Find()
    {
        Title("files-find — a folder of documents, and a question for each format");
        using var folder = await SampleFolder.ReadableAsync();
        var before = folder.Snapshot();
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await FreshManuals(docent);

        Say("Sync the folder:");
        var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        foreach (var change in synced.Changes) Show($"  {change}");
        Check("all 8 documents were added and are searchable", synced is { Added: 8, Counts.Searchable: 8, NotCovered.Count: 0 });

        foreach (var (question, name, page, headings, words) in new (string, string, int?, string, string)[]
                 {
                     ("경화 오븐은 몇 도에서 몇 시간 유지하나요?", "공정/oven-manual.pdf", 2, "경화 오븐 작업 표준 > 2. 경화", "오븐 온도는 150 ℃에서 4시간 유지한다."),
                     ("금형 온도는 몇 도로 관리하나요?", "공정/mold-check.docx", null, "금형 점검 지침 > 1. 공정 조건 > 1.1 온도와 압력", "금형 온도는 175 ℃ ± 5 ℃로 관리한다."),
                     ("출장 가면 숙박비는 하룻밤에 얼마까지 나오나요?", "인사/travel-cost.doc", null, "출장비 지급 기준 > 숙박비", "국내 출장의 숙박비는 하룻밤 9만원을 한도로 실비를 지급한다."),
                     ("연차휴가는 며칠 전까지 신청해야 하나요?", "인사/leave-rule.hwpx", null, "휴가 규정 > 제2장 연차휴가 > 제5조(연차의 사용)", "연차휴가는 시작일 사흘 전까지 부서장에게 신청한다."),
                     ("원본 HWP 파일의 내용", "source.hwp", null, "", "이것은 원본 HWP 파일의 내용입니다."),
                     ("에폭시 수지를 다룰 때 어떤 장갑을 끼나요?", "안전/protective-gear.md", null, "보호구 착용 안내 > 화학물질 취급", "에폭시 수지를 다룰 때는 니트릴 장갑을 끼고, 두 시간마다 새것으로 바꾼다."),
                     ("지하 주차장은 언제까지 공사하나요?", "parking-notice.txt", null, "", "지하 2층 주차장은 5월 11일부터 22일까지 바닥 도장 공사로 닫는다."),
                     ("저녁 배식은 몇 시에 끝나나요?", "old-notice.txt", null, "", "구내식당 저녁 배식은 오후 5시 40분에 시작해 7시에 끝난다."),
                 })
        {
            Say($"Ask «{question}»");
            var found = await manuals.Documents.SearchAsync(question, top: 1);
            Show(found);
            var best = found.Passages.FirstOrDefault();
            Check($"{name} comes first{(page is null ? "" : $", page {page}")}{(headings.Length == 0 ? "" : $", under «{headings}»")}, in its own words",
                best is not null && best.Document.Name == name && best.Page == page && string.Join(" > ", best.Headings) == headings && best.Text.Contains(words));
        }

        Say("Compare every document with the manuscript it was made from:");
        foreach (var info in await manuals.Documents.ListAsync())
        {
            var document = (await manuals.Documents.GetAsync(info.Name))!;
            Check($"{info.Name}: passages are slices of the text, and only white space lies between them", IsCovered(document));
            if (info.Name == "source.hwp") continue;
            var lines = SampleFolder.Manuscript(info.Name);
            Check($"{info.Name}: all {lines.Length} lines of the manuscript stand in a passage, to the character", lines.All(l => document.Passages.Any(p => p.Text.Contains(l, StringComparison.Ordinal))));
        }

        Check("the folder is as it was", folder.Snapshot() == before);
    }

    public async Task Reread()
    {
        Title("files-reread — from a passage back into the document");
        using var folder = await SampleFolder.ReadableAsync();
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await FreshManuals(docent);
        await manuals.Documents.SyncFolderAsync(folder.Path);

        Say("Ask «경화 온도를 몇 시간 유지하나요?»");
        var found = (await manuals.Documents.SearchAsync("경화 온도를 몇 시간 유지하나요?", top: 1)).Passages[0];
        Show(found);
        var location = found.Location.ToString();
        Show($"location: {location}");

        Say("Read that location with one passage before and after:");
        var window = await manuals.Documents.ReadAsync(PassageLocation.Parse(location), before: 1, after: 1);
        foreach (var passage in window.Passages) Show($"{(passage == window.Passage ? "→" : " ")} {passage}");
        Check("the middle one is the found passage, to the character", window.Passage.Text == found.Text && window.Position == 1);
        Check("the three follow each other in the document", window.Passages.Zip(window.Passages.Skip(1)).All(p => p.First.End <= p.Second.Start && p.First.Location.Number + 1 == p.Second.Location.Number) && window.Passages.Count == 3);
        foreach (var passage in window.Passages)
        {
            var page = string.Join(' ', SampleFolder.Manuscript(found.Document.Name, passage.Page));
            Check($"page {passage.Page} of the file has these words", passage.Text.Split('\n').All(line => page.Contains(line, StringComparison.Ordinal)));
        }

        Say("Move the folder away, and read the same location again:");
        folder.Move();
        var again = await manuals.Documents.ReadAsync(PassageLocation.Parse(location), before: 1, after: 1);
        Check("the same text, without the files", again.Text == window.Text && again.Passages.Select(p => p.Text).SequenceEqual(window.Passages.Select(p => p.Text)));

        Say("Sync from the new place:");
        await Refused("other_folder", () => manuals.Documents.SyncFolderAsync(folder.Path));
        var moved = await manuals.Documents.SyncFolderAsync(folder.Path, new FolderSyncOptions { FolderMoved = true });
        Show(moved);
        Check("told that the folder moved, everything is as it was", moved is { Unchanged: 8, FilesRead: 0, PassagesEmbedded: 0 });
    }

    public async Task Sync()
    {
        Title("files-sync — only what changed is read again");
        using var folder = await SampleFolder.ReadableAsync();
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await FreshManuals(docent);
        Show(await manuals.Documents.SyncFolderAsync(folder.Path));

        Say("Sync the same folder again:");
        var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        Check("everything unchanged, 0 files read, 0 passages embedded", synced is { Unchanged: 8, FilesRead: 0, PassagesEmbedded: 0 });

        Say("Edit one file, add one, delete one, rename one, and set the time of another:");
        folder.Write("안전/protective-gear.md", "# 보호구 착용 안내\n\n에폭시 수지를 다룰 때는 부틸 고무 장갑을 낀다.\n");
        folder.Write("parking-map.txt", "전기차 충전 자리는 지하 1층 기둥 B7 옆에 있다.\n");
        File.Delete(folder.At("old-notice.txt"));
        File.Move(folder.At("parking-notice.txt"), folder.At("주차장-안내.txt"));
        File.SetLastWriteTimeUtc(folder.At("공정/mold-check.docx"), DateTime.UtcNow.AddHours(-1));
        var before = folder.Snapshot();
        synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        foreach (var change in synced.Changes.Where(c => c.Outcome != DocumentOutcome.Unchanged)) Show($"  {change}");
        Check("added 1, changed 1, renamed 1, removed 1, unchanged 5", synced is { Added: 1, Changed: 1, Renamed: 1, Removed: 1, Unchanged: 5 });
        Check("only the added and the edited document were embedded", synced.PassagesEmbedded == 2);
        Check("the file with a new time and the same content is unchanged", synced.Changes.Single(c => c.Document.Name == "공정/mold-check.docx").Outcome == DocumentOutcome.Unchanged);

        Say("Ask for the old text, the deleted text and the renamed file:");
        var found = await manuals.Documents.SearchAsync("에폭시 수지 니트릴 장갑", top: 50);
        Show(found.Passages[0]);
        Check("the edited document answers with its new words only", found.Passages[0].Text.Contains("부틸 고무") && found.Passages.All(p => !p.Text.Contains("니트릴")));
        Check("nothing of the deleted document is found", (await manuals.Documents.SearchAsync("구내식당 저녁 배식", top: 50)).Passages.All(p => p.Document.Name != "old-notice.txt" && !p.Text.Contains("배식")));
        found = await manuals.Documents.SearchAsync("지하 2층 주차장 바닥 도장 공사", top: 50);
        Show(found.Passages[0]);
        Check("the renamed document is found under its new name only", found.Passages[0].Document.Name == "주차장-안내.txt" && found.Passages.All(p => p.Document.Name != "parking-notice.txt"));
        Check("the folder is as it was", folder.Snapshot() == before);
    }

    public async Task Unreadable()
    {
        Title("files-unreadable — what cannot be read is said, not left out");
        using var folder = SampleFolder.Empty();
        folder.CopyIn("readable/공정");
        folder.CopyIn("unreadable");
        await folder.AddHwpAsync("distribution.hwp", "76377f4c2a10981f382a4ba65ea3b2c9b771a28c6cc55c110ca8ead14f7cb01a");
        folder.Write("~$mold-check.docx", "an editor has the document open");
        folder.Write(".draft.txt", "a hidden file");
        var canClose = !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;
        if (canClose)
        {
            folder.Write("locked/plan.txt", "이 글은 열 수 없는 폴더 안에 있다.");
            Close(folder.At("locked"), true);
        }
        else
        {
            Show("note: this account can open every folder, so the folder without permission is left out.");
        }

        try
        {
            var before = folder.Snapshot();
            await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
            var manuals = await FreshManuals(docent);

            Say("Sync the folder:");
            var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
            Show(synced);
            var reasons = synced.NotCovered.ToDictionary(d => d.Name, d => d.Reason);
            var expected = new Dictionary<string, string?>
            {
                ["line-scan.pdf"] = "no_text", ["blank.docx"] = "no_text", ["half-scanned.pdf"] = "partial", ["contract.pdf"] = "encrypted", ["old-report.docx"] = "damaged",
                ["price-list.xlsx"] = "unsupported", ["empty.txt"] = "empty", ["distribution.hwp"] = "restricted",
            };
            if (canClose) expected["locked/"] = "unreadable_folder";
            Check("each has its own reason", reasons.Count == expected.Count && expected.All(e => reasons.GetValueOrDefault(e.Key) == e.Value));
            Check("lock files and hidden files are not documents", synced.Changes.All(c => !c.Document.Name.StartsWith('~') && !c.Document.Name.StartsWith('.')));

            Say("Ask for something that can be read:");
            var found = await manuals.Documents.SearchAsync("금형 온도는 몇 도로 관리하나요?", top: 1);
            Show(found);
            Check("it is found, and the search names what it did not cover", found.Passages[0].Document.Name == "mold-check.docx" && found.Explanation.NotCoveredCount == expected.Count);
            Check("the page that could be read is found", (await manuals.Documents.SearchAsync("gasket 2000 hours", top: 1)).Passages[0].Document.Name == "half-scanned.pdf");

            Say("Ask for the words of the notice that stands in for the locked Hangul text:");
            found = await manuals.Documents.SearchAsync("이 문서는 상위 버전의 배포용 문서입니다", top: 50);
            Check("no passage comes from it", found.Passages.All(p => p.Document.Name != "distribution.hwp"));

            Say("Ask in a way that finds nothing:");
            found = await manuals.Documents.SearchAsync("금형 온도", where: new Dictionary<string, object> { ["team"] = "없는 팀" });
            Show(found);
            Check("no passages, and still the same account of what is missing", found.Passages.Count == 0 && found.Explanation.NotCoveredCount == expected.Count);
            Check("the folder is as it was", folder.Snapshot() == before);

            Say("Replace a document that could be read with a broken file, and sync:");
            var whole = await File.ReadAllBytesAsync(folder.At("mold-check.docx"));
            await File.WriteAllBytesAsync(folder.At("mold-check.docx"), whole[..(whole.Length / 2)]);
            synced = await manuals.Documents.SyncFolderAsync(folder.Path);
            Show(synced);
            found = await manuals.Documents.SearchAsync("금형 온도는 몇 도로 관리하나요?", top: 50);
            Show(found.Explanation);
            Check("it no longer answers with its old text", found.Passages.All(p => p.Document.Name != "mold-check.docx"));
            Check("it is named as damaged", found.Explanation.NotCovered.Any(d => d is { Name: "mold-check.docx", Reason: "damaged" }));
        }
        finally
        {
            if (canClose) Close(folder.At("locked"), false);
        }
    }

    public async Task Attributes()
    {
        Title("files-attributes — a function says what is known about each document");
        using var folder = await SampleFolder.ReadableAsync();
        var before = folder.Snapshot();
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await FreshManuals(docent);
        await manuals.PutAsync(new DocentRecord("note-1", "연차휴가 규정이 곧 바뀐다는 메모."));

        Say("Sync, with the sub-folder as the team:");
        var byFolder = new FolderSyncOptions
        {
            Attributes = (name, text) => name.Split('/') is [var team, _] ? new Dictionary<string, object> { ["team"] = team } : null,
        };
        Show(await manuals.Documents.SyncFolderAsync(folder.Path, byFolder));

        Say("Ask «온도와 휴가» where team = 인사:");
        var found = await manuals.Documents.SearchAsync("온도와 휴가", top: 50, where: new Dictionary<string, object> { ["team"] = "인사" });
        foreach (var passage in found.Passages.Take(2)) Show(passage);
        Show(found.Explanation);
        Check("only passages of that team's documents, all of them", found.Passages.Select(p => p.Document.Name).Distinct().Order(StringComparer.Ordinal).SequenceEqual(["인사/leave-rule.hwpx", "인사/travel-cost.doc"]));

        Say("Change a file, and sync with a function that gives an attribute nobody declared:");
        var untouched = await Everything(manuals);
        var original = await File.ReadAllBytesAsync(folder.At("parking-notice.txt"));
        var time = File.GetLastWriteTimeUtc(folder.At("parking-notice.txt"));
        folder.Write("parking-notice.txt", "주차장 공사가 끝났다.\n");
        var refusal = await Refused("unknown_attribute", () => manuals.Documents.SyncFolderAsync(folder.Path, new FolderSyncOptions
        {
            Attributes = (name, text) => name == "안전/protective-gear.md" ? new Dictionary<string, object> { ["room"] = "3층" } : null,
        }));
        Check("the refusal names the attribute and the document", refusal?.Subject == "room" && refusal.Message.Contains("안전/protective-gear.md"));
        Check("the collection is as it was before the sync", await Everything(manuals) == untouched);
        await File.WriteAllBytesAsync(folder.At("parking-notice.txt"), original);
        File.SetLastWriteTimeUtc(folder.At("parking-notice.txt"), time);

        Say("Sync once more. The record that was put directly is no file, and stays:");
        Show(await manuals.Documents.SyncFolderAsync(folder.Path, byFolder));
        Check("the record is still there", (await manuals.SearchAsync("연차휴가 메모", top: 1)).Hits is [{ Id: "note-1" }]);
        Check("the folder is as it was", folder.Snapshot() == before);
    }

    public async Task Interrupt()
    {
        Title("files-interrupt — killed, doubled and watched, the result is the same");
        using var folder = SampleFolder.Empty();
        for (var i = 1; i <= 60; i++)
            folder.Write($"notes/{i:00}.txt", string.Join('\n', Enumerable.Range(1, 30).Select(line => $"설비 {i}번의 점검 {line}회차 기록: 진동 {i * line % 17} mm/s, 온도 {40 + (i + line) % 30} ℃, 특이 사항 없음.")));
        var before = folder.Snapshot();
        await using var server = MockModelServer.Start();
        var connection = await options.Place.BesideAsync("files", Scenarios.RemoteEmbedding(server));
        await using var docent = await DocentClient.OpenAsync(connection);

        Say("Sync the folder in one go, to compare with:");
        var once = await FreshManuals(docent, "once");
        Show(await once.Documents.SyncFolderAsync(folder.Path));
        var expected = await Everything(once);

        Say("A process syncs the same folder into another collection, and is killed on the way:");
        var manuals = await FreshManuals(docent);
        server.Delay = TimeSpan.FromMilliseconds(40);
        long done;
        using (var loader = Child("files-loader", connection, folder.Path))
        {
            while ((done = (await manuals.Documents.CountAsync()).Searchable) < 10) await Task.Delay(20);
            await loader.Kill();
        }

        done = (await manuals.Documents.CountAsync()).Searchable;
        Show($"killed with {done} of 60 documents searchable");
        Check("it was in the middle", done is > 0 and < 60);
        var found = await manuals.Documents.SearchAsync("설비 1번의 점검 기록", top: 3);
        foreach (var passage in found.Passages) Show($"  {passage.Document.Name}, {passage.Place}  {passage.Text[..40]}…");
        Show($"  {found.Explanation}");
        Check("what was loaded is found", found.Passages.Count == 3);

        Say("Another process describes the instance:");
        using (var witness = Child("describe", connection, folder.Path)) Check("it says that a synchronization is unfinished", (await witness.Finish()).Contains("unfinished"));

        Say("Sync again:");
        server.Delay = TimeSpan.Zero;
        var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        Check("finished, with nothing left behind", synced.Counts is { Searchable: 60, Lagging: 0, Folder.IsUnfinished: false });
        Check("the same documents and passages as in one go", await Everything(manuals) == expected);

        Say("Two processes sync the folder into an empty collection at once, while a third one reads:");
        manuals = await FreshManuals(docent);
        server.Delay = TimeSpan.FromMilliseconds(10);
        using (var reader = Child("files-reader", connection, folder.Path))
        {
            await reader.Until("waiting");
            using (var a = Child("files-loader", connection, folder.Path, "--name", "A"))
            using (var b = Child("files-loader", connection, folder.Path, "--name", "B"))
                await Task.WhenAll(a.Finish(), b.Finish());
            Check("the same documents and passages as in one go", await Everything(manuals) == expected);
            var counts = await manuals.Documents.CountAsync();
            Show(counts);
            Check("nothing is behind or unfinished", counts is { Searchable: 60, Lagging: 0, Folder.IsUnfinished: false });

            Say("One document is written anew ten times, synced each time, while the reader keeps asking for it:");
            for (var edition = 1; edition <= 10; edition++)
            {
                folder.Write("handbook.txt", Edition(edition));
                await manuals.Documents.SyncFolderAsync(folder.Path);
                await reader.Until($"sees edition {edition}");
            }

            reader.Go();
            var seen = await reader.Finish();
            Check("the reader found documents while they were being loaded", seen.Contains("found while loading: yes"));
            Check("the reader saw every edition of the handbook, and never two together", seen.Contains("editions seen: 10 · mixed answers: 0"));
        }

        File.Delete(folder.At("handbook.txt"));
        Check("the folder is as it was", folder.Snapshot() == before);
    }

    /// <summary>One side of files-interrupt: syncs a folder.</summary>
    public async Task Loader()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await docent.Collections.GetAsync("manuals");
        Show(await manuals.Documents.SyncFolderAsync(options.Folder!));
    }

    /// <summary>The other side: asks again and again until told to stop.</summary>
    public async Task Reader()
    {
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await docent.Collections.GetAsync("manuals");
        Show("waiting");
        var stop = Task.Run(Console.ReadLine);
        var whileLoading = false;
        var editions = new HashSet<string>();
        var (asked, mixed) = (0, 0);
        while (!stop.IsCompleted)
        {
            var found = await manuals.Documents.SearchAsync("안전 수칙 판", top: 100);
            asked++;
            whileLoading |= found.Passages.Count > 0 && found.Explanation.Folder is { IsUnfinished: true };
            var seen = found.Passages.Where(p => p.Document.Name == "handbook.txt").Select(p => p.Text[..p.Text.IndexOf(' ')]).Distinct().ToArray();
            foreach (var edition in seen)
                if (editions.Add(edition)) Show($"sees edition {edition[..^1]}");
            if (seen.Length > 1) mixed++;
        }

        Show($"asked {asked} times · found while loading: {(whileLoading ? "yes" : "no")} · editions seen: {editions.Count} · mixed answers: {mixed}");
    }

    public async Task Long()
    {
        Title("files-long — hundreds of pages, cut to what the model takes");
        using var folder = SampleFolder.Empty();
        var text = LongText.Write(out var landmarks);
        folder.Write("plant-handbook.md", text);
        var before = folder.Snapshot();
        await using var docent = await DocentClient.OpenAsync(options.Place.Connection);
        var manuals = await FreshManuals(docent);

        Say($"Sync a document of {text.Length:N0} characters, about {text.Length / 1200} printed pages:");
        var watch = Stopwatch.StartNew();
        Show(await manuals.Documents.SyncFolderAsync(folder.Path));
        Show($"took {watch.Elapsed.TotalSeconds:0.0} s with {docent.EmbeddingSpace}");
        var document = (await manuals.Documents.GetAsync("plant-handbook.md"))!;
        if (manuals.Documents.MaxPassageTokens is { } limit)
        {
            var longest = document.Passages.Max(p => p.Tokens ?? 0);
            Show($"{document.Passages.Count} passages · longest {longest} tokens · the model takes {limit}");
            Check("every passage is counted, and none is longer than the model takes", document.Passages.All(p => p.Tokens is > 0 && p.Tokens <= limit));
        }
        else
        {
            Show($"{document.Passages.Count} passages · longest {document.Passages.Max(p => p.Text.Length)} characters of {manuals.Documents.MaxPassageLength} · this model has no tokens; run 'prepare-model' to see them counted");
        }

        foreach (var (where, question, words) in landmarks)
        {
            Say($"Ask for something that stands only {where}: «{question}»");
            var found = (await manuals.Documents.SearchAsync(question, top: 1)).Passages[0];
            Show($"{found.Document.Name}, {found.Place}\n  {found.Text[..Math.Min(160, found.Text.Length)].Replace('\n', ' ')}…");
            Check("it comes first", found.Text.Contains(words));
        }

        Say("Put the passages together again:");
        var at = 0;
        var left = 0;
        foreach (var passage in document.Passages)
        {
            left += document.Text[at..passage.Start].Count(c => !char.IsWhiteSpace(c));
            at = passage.End;
        }

        left += document.Text[at..].Count(c => !char.IsWhiteSpace(c));
        Show($"{document.Text.Length:N0} characters of text · {document.Passages.Sum(p => p.Text.Length):N0} in passages · {left} left out that are not white space");
        Check("they are the whole text but for white space", left == 0 && IsCovered(document));
        Check("the folder is as it was", folder.Snapshot() == before);
    }

    public async Task EngineFault()
    {
        Title("files-engine-fault — the embedding server is down; the files are not read twice");
        using var folder = await SampleFolder.ReadableAsync();
        var before = folder.Snapshot();
        var server = MockModelServer.Start();
        var connection = await options.Place.BesideAsync("files", Scenarios.RemoteEmbedding(server));
        await using var docent = await DocentClient.OpenAsync(connection);
        var manuals = await FreshManuals(docent);
        var port = new Uri(server.Endpoint).Port;

        Say("The server goes down. Sync the folder:");
        await server.DisposeAsync();
        var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        Show($"  {synced.Changes[0]}");
        Check("all 8 are stored, none is searchable yet, and nothing was thrown", synced is { Added: 8, Counts: { Searchable: 0, Lagging: 8 }, Problem: not null });

        Say("The server comes back. Sync again:");
        await using var recovered = MockModelServer.Start(port);
        synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        Check("0 files read, all 8 searchable", synced is { FilesRead: 0, Unchanged: 8, Counts: { Searchable: 8, Lagging: 0 }, Problem: null });
        var requests = recovered.Requests;
        synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Check("one more sync asks the server for nothing", recovered.Requests == requests && synced.PassagesEmbedded == 0);
        var found = await manuals.Documents.SearchAsync("금형 온도는 175 ℃ ± 5 ℃로 관리한다", top: 1);
        Show(found);
        Check("they are found", found.Passages[0].Document.Name == "공정/mold-check.docx");
        Check("the folder is as it was", folder.Snapshot() == before);
    }

    private static string Edition(int edition) => string.Join('\n', Enumerable.Range(1, 120).Select(i => $"{edition}판 안전 수칙 {i}조: 작업을 시작하기 전에 주변을 살피고 이상이 있으면 알린다."));

    private static bool IsCovered(StoredDocument document)
    {
        var at = 0;
        foreach (var passage in document.Passages)
        {
            if (document.Text[passage.Start..passage.End] != passage.Text || !string.IsNullOrWhiteSpace(document.Text[at..passage.Start])) return false;
            at = passage.End;
        }

        return string.IsNullOrWhiteSpace(document.Text[at..]);
    }

    /// <summary>All documents with their passages and attributes, as one text to compare.</summary>
    private static async Task<string> Everything(DocentCollection collection)
    {
        var all = new List<string>();
        foreach (var info in await collection.Documents.ListAsync())
        {
            var document = (await collection.Documents.GetAsync(info.Name))!;
            all.Add($"{info.Name} {info.Hash} {info.Index} {string.Join(',', info.Attributes)} {string.Join('|', document.Passages.Select(p => $"{p.Start}-{p.End} {p.Text}"))}");
        }

        return string.Join('\n', all);
    }

    private static async Task<DocentCollection> FreshManuals(DocentClient docent, string name = "manuals")
    {
        if ((await docent.Collections.ListAsync()).Any(c => c.Name == name)) await docent.Collections.DeleteAsync(name, confirm: name);
        return await docent.Collections.EnsureAsync(name, c => c.Attribute("team", AttributeType.String));
    }

    private static ChildProcess Child(string command, string connection, string folder, params string[] more) =>
        new(command, [command, "--connection", connection, "--folder", folder, .. more]);

    private static void Close(string folder, bool closed)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, closed ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
