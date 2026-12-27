using System.Text;
using LMSupply.Ocr;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>Pages that are pictures: scans, and pages pasted as an image.</summary>
internal sealed class PictureScenarios(Options options)
{
    private const string Scan = "inspection-scan.pdf", Mixed = "line-manual.pdf", Text = "oven-manual.pdf";

    /// <summary>Questions whose answer only a picture holds: the document, the page and words that must be there.</summary>
    private static readonly (string Question, string Name, int Page, string Words)[] Questions =
    [
        ("V-13 밸브는 며칠마다 점검하나요?", Scan, 2, "45일"),
        ("부품 창고 문은 몇 시에 잠그나요?", Scan, 3, "창고"),
        ("컨베이어 벨트의 장력은 얼마로 맞추나요?", Mixed, 2, "320"),
    ];

    private string Local => $"Page Reading=local;Page Reading Model=\"{options.PageModelFolder}\"";

    public async Task Read()
    {
        if (!HasModel("pictures")) return;
        Title("pictures — scanned pages, read by a model inside this program");
        using var folder = Folder();
        await ReadAsync(Local, Path.GetFileName(options.PageModelFolder), folder);
        await TurnedAsync();
    }

    public async Task Remote()
    {
        if (!HasModel("pictures-remote")) return;
        Title("pictures-remote — the same with a vision model behind an OpenAI-compatible address");
        const string key = "sk-of-the-page-reader";
        await using var models = await SeeingAsync();
        models.Key = key;
        using var folder = Folder();
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(new Both(console, output));
        try
        {
            await ReadAsync(Remote(models, key), MockModelServer.VisionModel, folder);
            Check($"the server was shown the 4 pages that are pictures and nothing else ({models.Pictures})", models.Pictures == 4);

            Say("Name a wrong address, and a wrong key:");
            await Refused("page_reading_endpoint_wrong", async () => { await using var _ = await DocentClient.OpenAsync(options.Beside("wrong", options.Embedding) + ";" + Remote(models, key).Replace("/v1", "/v2", StringComparison.Ordinal)); });
            await Refused("page_reading_key_refused", async () => { await using var _ = await DocentClient.OpenAsync(options.Beside("wrong", options.Embedding) + ";" + Remote(models, "sk-another")); });
        }
        finally
        {
            Console.SetOut(console);
        }

        Check("the key is nowhere in this output", !output.ToString().Contains(key, StringComparison.Ordinal));
    }

    public async Task Later()
    {
        if (!HasModel("pictures-later")) return;
        Title("pictures-later — the model comes later, and then another one");
        await using var models = await SeeingAsync();
        using var folder = Folder();

        Say("Sync without a model that reads pages:");
        await using (var docent = await DocentClient.OpenAsync(options.Place.Connection))
        {
            var manuals = await Fresh(docent, "later");
            var synced = await SyncAsync(manuals, folder);
            Check("the scan has no text, and the mixed document is partial", ReasonOf(synced, Scan) == "no_text" && ReasonOf(synced, Mixed) == "partial" && ReasonOf(synced, Text) is null);
        }

        Say("Name a model in the connection string, and sync again:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Remote(models))))
        {
            var manuals = await docent.Collections.GetAsync("later");
            var synced = await SyncAsync(manuals, folder);
            Check("only the 2 files with unread pages were opened, and 4 pages read", synced is { FilesRead: 2, PagesReadFromPictures: 4, NotCovered.Count: 0 });
            await AskAsync(manuals, MockModelServer.VisionModel);

            Say("Sync once more:");
            var shown = models.Pictures;
            synced = await SyncAsync(manuals, folder);
            Check("no file was opened and the model was not called", synced is { FilesRead: 0, PagesReadFromPictures: 0, Unchanged: 3 } && models.Pictures == shown);
        }

        Say("Name another model:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Remote(models).Replace(MockModelServer.VisionModel, "mock-vision-2", StringComparison.Ordinal))))
        {
            var manuals = await docent.Collections.GetAsync("later");
            var synced = await SyncAsync(manuals, folder);
            Check("only the pages that are pictures were read again", synced is { FilesRead: 2, PagesReadFromPictures: 4, Changed: 2, Unchanged: 1 });
            await AskAsync(manuals, "mock-vision-2");
        }
    }

    public async Task Fail()
    {
        if (!HasModel("pictures-fail")) return;
        Title("pictures-fail — a page that could not be read is not a page without words");
        await using var models = await SeeingAsync();
        using var folder = Folder();

        Say("Let the model see every page once, so that the time it takes to look does not count as being late:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Remote(models))))
            await SyncAsync(await Fresh(docent, "seen"), folder);

        models.Blunders = seen => seen.Contains("서명", StringComparison.Ordinal) ? new Blunder(Status: 400)
            : seen.Contains("V-13", StringComparison.Ordinal) ? new Blunder(seen, Delay: TimeSpan.FromSeconds(6))
            : seen.Contains("창고", StringComparison.Ordinal) ? new Blunder(string.Concat(Enumerable.Repeat("부품 창고 문은 잠근다.\n", 80)))
            : new Blunder("NO TEXT");

        Say("Sync while the model refuses one page, is late for one, repeats itself on one, and sees no words on one:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Remote(models) + ";Page Reading Timeout=3")))
        {
            var manuals = await Fresh(docent, "failing");
            var synced = await SyncAsync(manuals, folder);
            var scan = synced.NotCovered.SingleOrDefault(d => d.Name == Scan);
            Check("the three pages are named, each with its own cause", scan is { Reason: "pictures_not_read", Pages.Unread: [1, 2, 3] }
                && scan.Detail!.Contains("page 1 could not be read from its picture: the model's server answered HTTP 400") && scan.Detail.Contains("page 2 could not be read from its picture: the model did not answer in 3 s") && scan.Detail.Contains("page 3 could not be read from its picture: the model repeated itself"));
            Check("the page without words is not a failure", synced is { NotCovered.Count: 1, PagesReadFromPictures: 1 });
            var found = await manuals.Documents.SearchAsync("오븐 온도는 몇 도에서 유지하나요?", top: 1);
            Show(found);
            Check("the other pages are found, and the search says what it did not cover", found.Passages[0].Document.Name == Text && found.Explanation.ToString().Contains($"{Scan} (pictures_not_read)", StringComparison.Ordinal));

            Say("The model is well again. Sync:");
            models.Blunders = null;
            var shown = models.Pictures;
            synced = await SyncAsync(manuals, folder);
            Check("only the three pages were shown to the model again, and everything is covered", models.Pictures - shown == 3 && synced is { FilesRead: 1, NotCovered.Count: 0 });
        }

        Say("Allow 2 pages of a document:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Remote(models) + ";Page Reading Limit=2")))
        {
            var manuals = await Fresh(docent, "limited");
            var synced = await SyncAsync(manuals, folder);
            Check("the page beyond the limit is named", synced.NotCovered is [{ Name: Scan, Reason: "partial", Pages.Unread: [3] } scan] && scan.Detail!.Contains("the limit is 2 pages", StringComparison.Ordinal));
            var found = await manuals.Documents.SearchAsync("V-13 밸브는 며칠마다 점검하나요?", top: 1);
            Show(found);
            Check("a search says so", found.Explanation.ToString().Contains($"{Scan} page 3 (partial)", StringComparison.Ordinal));
        }
    }

    private async Task ReadAsync(string reading, string model, SampleFolder folder)
    {
        Say("Sync without reading pictures, to compare:");
        var plain = new Dictionary<string, StoredDocument>();
        await using (var docent = await DocentClient.OpenAsync(options.Place.Connection))
        {
            var manuals = await Fresh(docent, "plain");
            await SyncAsync(manuals, folder);
            foreach (var name in new[] { Text, Mixed }) plain[name] = (await manuals.Documents.GetAsync(name))!;
        }

        Say("Sync with a model that reads pages:");
        await using (var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(reading)))
        {
            var manuals = await Fresh(docent, "scanned");
            var synced = await SyncAsync(manuals, folder);
            Check("all three are searchable, and 4 pages were read from pictures", synced is { Counts.Searchable: 3, PagesReadFromPictures: 4, NotCovered.Count: 0 });
            await AskAsync(manuals, model);

            Say("Compare the files' own words with those of the first sync:");
            foreach (var name in new[] { Text, Mixed })
            {
                var own = (await manuals.Documents.GetAsync(name))!.Passages.Where(p => p.ReadBy is null).Select(Facts);
                Check($"{name}: the same words, places and spans, and none of them is said to come from a picture", own.SequenceEqual(plain[name].Passages.Select(Facts)));
            }
        }

        static (string, int?, string, int, int) Facts(Passage p) => (p.Text, p.Page, string.Join(" > ", p.Headings), p.Start, p.End);
    }

    /// <summary>Paper that lay on its side or its head in the scanner, in a file that does not say so.</summary>
    private async Task TurnedAsync()
    {
        const string upright = "/MediaBox [0 0 594.95996 841.91998]";
        var scan = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Path.Combine(SampleFolder.Source, "pictures", Scan)));
        await using var docent = await DocentClient.OpenAsync(await options.Place.ReadingAsync(Local));
        foreach (var degrees in new[] { 90, 180, 270 })
        {
            Say($"Read the scan turned by {degrees} degrees:");
            var manuals = await Fresh(docent, "turned");
            var turned = scan.Replace(upright, $"/Rotate {degrees} /MediaBox [0 0 595 842]".PadRight(upright.Length), StringComparison.Ordinal);
            Show(await manuals.Documents.PutAsync("turned.pdf", Encoding.Latin1.GetBytes(turned)));
            var best = (await manuals.Documents.SearchAsync("V-13 밸브는 며칠마다 점검하나요?", top: 1)).Passages.FirstOrDefault();
            Show(best?.ToString() ?? "nothing");
            Check("the answer is found on its page", best is { Page: 2 } && best.Text.Contains("45일", StringComparison.Ordinal));
        }
    }

    private static async Task AskAsync(DocentCollection manuals, string model)
    {
        foreach (var (question, name, page, words) in Questions)
        {
            Say($"Ask «{question}»");
            var found = await manuals.Documents.SearchAsync(question, top: 1);
            Show(found);
            var best = found.Passages.FirstOrDefault();
            Check($"{name} comes first, page {page}, read from a picture by {model}", best is not null && best.Document.Name == name && best.Page == page && best.ReadBy == model && best.Text.Contains(words, StringComparison.Ordinal));
            if (best is null) continue;
            var again = (await manuals.Documents.ReadAsync(PassageLocation.Parse(best.Location.ToString()))).Passage;
            Check("read again by its location, it says the same", again.Text == best.Text && again.ReadBy == model && again.ToString().Contains($"read from a picture by {model}", StringComparison.Ordinal));
        }
    }

    private static async Task<FolderSyncResult> SyncAsync(DocentCollection manuals, SampleFolder folder)
    {
        var synced = await manuals.Documents.SyncFolderAsync(folder.Path);
        Show(synced);
        foreach (var change in synced.Changes) Show($"  {change}");
        return synced;
    }

    private static async Task<DocentCollection> Fresh(DocentClient docent, string name)
    {
        if ((await docent.Collections.ListAsync()).Any(c => c.Name == name)) await docent.Collections.DeleteAsync(name, confirm: name);
        return await docent.Collections.EnsureAsync(name);
    }

    private static SampleFolder Folder()
    {
        var folder = SampleFolder.Empty();
        folder.CopyIn("pictures");
        File.Copy(Path.Combine(SampleFolder.Source, "readable", "공정", Text), folder.At(Text));
        return folder;
    }

    private static string? ReasonOf(FolderSyncResult synced, string name) => synced.Changes.Single(c => c.Document.Name == name).Document.Reason;

    private static string Remote(MockModelServer models, string? key = null) =>
        $"Page Reading=openai;Page Reading Endpoint={models.Endpoint};Page Reading Model={MockModelServer.VisionModel}" + (key is null ? "" : $";Page Reading Key={key}");

    /// <summary>A model server that really looks at the pictures: with the same small model, behind the address of a large one.</summary>
    private async Task<MockModelServer> SeeingAsync()
    {
        var ocr = await LocalOcr.LoadAsync(Path.Combine(options.PageModelFolder, "det.onnx"), Path.Combine(options.PageModelFolder, "rec.onnx"), new OcrOptions { DisableAutoDownload = true });
        var one = new SemaphoreSlim(1);
        var seen = new Dictionary<string, string>();
        var models = MockModelServer.Start();
        models.Sight = async picture =>
        {
            await one.WaitAsync();
            try
            {
                var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture));
                return seen.TryGetValue(key, out var words) ? words : seen[key] = (await ocr.RecognizeAsync(picture)).GetTextWithLayout();
            }
            finally
            {
                one.Release();
            }
        };
        return models;
    }

    private bool HasModel(string scenario)
    {
        if (File.Exists(Path.Combine(options.PageModelFolder, "rec.onnx"))) return true;
        Title(scenario);
        Check($"there is a model that reads pages at {options.PageModelFolder}; 'prepare-model' downloads it once", false);
        return false;
    }

    /// <summary>Writes to two places.</summary>
    private sealed class Both(TextWriter first, TextWriter second) : TextWriter
    {
        public override Encoding Encoding => first.Encoding;

        public override void Write(char value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void Write(string? value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void WriteLine(string? value) => Write(value + NewLine);
    }
}
