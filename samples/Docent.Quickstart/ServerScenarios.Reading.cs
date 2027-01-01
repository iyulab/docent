using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>Pages that are pictures, workbooks and slides, read by a server.</summary>
internal sealed partial class ServerScenarios
{
    public async Task Reading()
    {
        Title("server-reading — scanned pages, workbooks and slides, read by a model from the image of the models");
        const string image = "docent-quickstart-model";
        var id = $"docent-quickstart-{Guid.NewGuid().ToString("N")[..8]}";
        await ServerContainer.BuiltAsync();
        await Docker.BuildAsync(image, "Dockerfile.model", "--build-arg", $"DOCENT={ServerContainer.Image}");
        await Docker.RunAsync("network", "create", "--internal", id);
        await Docker.RunAsync("volume", "create", id);
        // A database on this machine is out of reach from a network without a way out.
        var shut = options.HasDatabase ? null : id;
        Say(shut is null ? "The store is a database, so the server is on a network with a way out." : "The server is on a network without a way out.");
        try
        {
            var files = await Docker.RunAsync("create", "--platform", Docker.Platform, "--volume", $"{id}:/models", image, "files");
            await Docker.RunAsync("rm", files.Split('\n')[^1]);
            await SameAsync("pictures", new() { Network = shut, Models = id }, o => new PictureScenarios(o).Read());
            await SameAsync("sheets", new() { Network = shut }, o => new SheetScenarios(o).Find());
            await SameAsync("slides", new() { Network = shut, Models = id }, o => new SlideScenarios(o).Find());
            await SameAsync("fail", new(), o => new PictureScenarios(o).Fail());
            await AgentsAsync(new() { Network = shut, Models = id });
        }
        finally
        {
            await Docker.TryAsync("volume", "rm", id);
            await Docker.TryAsync("network", "rm", id);
        }

        await LongScanAsync();
    }

    /// <summary>Runs a scenario inside the program and with servers, and compares what is printed.</summary>
    private async Task SameAsync(string name, ServerContainer.More more, Func<Options, Task> run)
    {
        await using var servers = new Servers(options, await StartAsync("read_" + name, options.Embedding, more), "read_" + name, more);
        await servers.OpenAsync();
        var expected = Comparable(await CaptureAsync(() => run(options), isShown: false), onlyChecks: false);
        var seen = Comparable(await CaptureAsync(() => run(options.At(servers)), isShown: true), onlyChecks: false);
        foreach (var line in expected.Except(seen).Take(5)) Show($"- {line}");
        foreach (var line in seen.Except(expected).Take(5)) Show($"+ {line}");
        Check($"{name}: the same output as with the instance inside the program ({expected.Length} lines)", expected.SequenceEqual(seen));
        if (more.Network is null) return;
        var (connections, datagrams) = await servers.Current.OutgoingAsync();
        Show($"connections the server tried to open: {connections} · datagrams it sent, such as for names: {datagrams}");
        Check("it never tried to reach anything", (connections, datagrams) == (0, 0));
    }

    private async Task AgentsAsync(ServerContainer.More more)
    {
        Say("Ask as an agent:");
        await using var server = await StartAsync("read_agent", $"{options.Embedding};Page Reading=local;Page Reading Model=/models/{Path.GetFileName(options.PageModelFolder)}", more);
        await using var docent = await DocentClient.OpenAsync(await server.ConnectAsync("t1"));
        var manuals = await docent.Collections.EnsureAsync("manuals");
        using var folder = SampleFolder.Empty();
        foreach (var part in new[] { "pictures", "sheets", "slides" }) folder.CopyIn(part);
        await manuals.Documents.SyncFolderAsync(folder.Path);
        await using var agent = await AgentAsync(server, "read");
        Check("there are still five tools", (await agent.ListToolsAsync()).Count == 5);
        var found = await CallAsync(agent, "search", new { query = "V-13 밸브는 며칠마다 점검하나요?", limit = 1 });
        Show(Words(found));
        foreach (var (tool, answer) in new[] { ("search", found), ("fetch", await CallAsync(agent, "fetch", new { id = Text(Passages(found)[0], "id"), before = 0, after = 0 })) })
        {
            var passage = Passages(answer)[0];
            Check($"{tool} says that it was read from a picture, by which model, and on which page",
                Text(passage, "read_from") == "picture" && Text(passage, "read_by") == Path.GetFileName(options.PageModelFolder) && passage.GetProperty("page").GetInt32() == 2 && Words(answer).Contains("read from a picture by"));
        }

        var id = Text(Passages(found)[0], "id");
        found = await CallAsync(agent, "find", new { id, text = "V-99" });
        Show(Words(found));
        Check("characters that find does not see in a scan may have been misread, and it says so", Status(found) == "no_match" && Words(found).Contains("read from pictures"));

        found = await CallAsync(agent, "search", new { query = "PTFE 밸브 시트의 재고는 몇 개인가요?", limit = 1 });
        Show(Words(found));
        var row = Passages(found)[0];
        Check("a row of a workbook comes with its sheet, its cells and what stands above them", (Text(row, "sheet"), Text(row, "cells"), Text(row, "column_headers")) == ("예비품", "A2:D4", "품목 | 규격 | 재고 | 단가"));
        found = await CallAsync(agent, "search", new { query = "V-13 은 어느 팀이 맡는다고 말하나요?", limit = 5 });
        Check("a speaker's note says that it is one, and on which slide", Passages(found).Any(p => p.TryGetProperty("part", out var part) && part.GetString() == "speaker_notes" && p.GetProperty("slide").GetInt32() == 3));
    }

    private async Task LongScanAsync()
    {
        const int pages = 300;
        Say($"One tenant uploads a scan of {pages} pages, and right after it another one a text:");
        await using var models = MockModelServer.Start();
        models.Sight = _ => Task.FromResult("보일러 점검 기록부의 한 쪽이다.");
        models.Blunders = seen => new Blunder(seen, Delay: TimeSpan.FromMilliseconds(100));
        await using var server = await StartAsync("reading_long", $"{options.Embedding};Page Reading=openai;Page Reading Endpoint={models.Endpoint};Page Reading Model={MockModelServer.VisionModel};Page Reading Limit={pages}");
        var (t1, t2) = (await server.IssueAsync("t1", "write"), await server.IssueAsync("t2", "write"));
        foreach (var key in new[] { t1, t2 }) await server.SendAsync(key, HttpMethod.Put, "/v1/collections/c", "{}");
        await server.SendAsync(t1, HttpMethod.Put, "/v1/collections/c/documents/scan.pdf", file: Scan(pages));
        var watch = Stopwatch.StartNew();
        await server.SendAsync(t2, HttpMethod.Put, "/v1/collections/c/documents/only.txt", file: "단 하나의 문서"u8.ToArray());
        while (!(await server.SendAsync(t2, HttpMethod.Post, "/v1/collections/c/documents/search", """{"query":"단 하나"}""")).Body.Contains("only.txt")) await Task.Delay(50);
        Show($"the text was found after {watch.Elapsed.TotalSeconds:0.0} s, with {models.Pictures} of {pages} pages read");
        Check("the scan is not done yet", State((await ScanAsync()).Json) != "searchable");

        Say("End the server the hard way in the middle, and start it again:");
        while (models.Pictures < pages / 3) await Task.Delay(50);
        await server.KillAsync();
        var before = models.Pictures;
        await server.StartAgainAsync();
        await server.SettledAsync();
        var scan = (await ScanAsync()).Json;
        Show($"{before} pages were shown to the model before, {models.Pictures - before} after · {State(scan)} · {scan.GetProperty("pages").GetProperty("from_pictures")} pages from pictures");
        Check("it went on where it was: all pages are there, and only those on their way when it ended were read twice",
            State(scan) == "searchable" && scan.GetProperty("pages").GetProperty("from_pictures").GetInt32() == pages && models.Pictures - pages is >= 0 and <= 8);

        Task<Answer> ScanAsync() => server.SendAsync(t1, HttpMethod.Get, "/v1/collections/c/documents/scan.pdf");
    }

    /// <summary>A PDF file with nothing but a small picture on each page.</summary>
    private static byte[] Scan(int pages)
    {
        var file = new StringBuilder("%PDF-1.4\n");
        var places = new List<int>();
        Add("<</Type/Catalog/Pages 2 0 R>>");
        Add($"<</Type/Pages/Count {pages}/Kids[{string.Join(' ', Enumerable.Range(0, pages).Select(i => $"{5 + i} 0 R"))}]>>");
        Add("<</Type/XObject/Subtype/Image/Width 8/Height 8/BitsPerComponent 1/ColorSpace/DeviceGray/Filter/ASCIIHexDecode/Length 17>>stream\nAA55AA55AA55AA55>\nendstream");
        Add("<</Length 28>>stream\nq 200 0 0 200 0 0 cm /P Do Q\nendstream");
        for (var i = 0; i < pages; i++) Add("<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R/Resources<</XObject<</P 3 0 R>>>>>>");
        var table = file.Length;
        file.Append($"xref\n0 {places.Count + 1}\n0000000000 65535 f \n");
        foreach (var place in places) file.Append($"{place:0000000000} 00000 n \n");
        file.Append($"trailer<</Size {places.Count + 1}/Root 1 0 R>>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(file.ToString());

        void Add(string body)
        {
            places.Add(file.Length);
            file.Append($"{places.Count} 0 obj\n{body}\nendobj\n");
        }
    }
}
