using System.Security.Cryptography;
using Docent.Pages;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqlitePictureTests : PictureTests
{
    private protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresPictureTests(PostgresServer server) : PictureTests
{
    private protected override Store Store { get; } = new PostgresStore(server);
}

public sealed class RemoteSqlitePictureTests : PictureTests
{
    private protected override Store Store { get; } = new RemoteStore(new SqliteStore());
}

public sealed class RemotePostgresPictureTests(PostgresServer server) : PictureTests
{
    private protected override Store Store { get; } = new RemoteStore(new PostgresStore(server));
}

/// <summary>Pages that are pictures are read by a model, and nothing about that is passed off as the file's own words.</summary>
public abstract class PictureTests : IAsyncDisposable
{
    private const string Scan = "inspection-scan.pdf", Mixed = "line-manual.pdf", Text = "oven-manual.pdf";

    private static readonly Lazy<Task<Dictionary<string, string>>> Seen = new(SeeAsync);

    private readonly MockModelServer _models = MockModelServer.Start();
    private readonly TemporaryFolder _folder = new();

    protected PictureTests()
    {
        _models.Sight = async png => (await Seen.Value)[Hash(png)];
        foreach (var (from, name) in new[] { ("pictures", Scan), ("pictures", Mixed), ("readable/공정", Text) })
        {
            File.Copy(Path.Combine(SampleDocuments.Root, from, name), _folder.At(name));
            _folder.Age(name);
        }
    }

    private protected abstract Store Store { get; }

    private string Reading => $"{Store.Deterministic};Page Reading=openai;Page Reading Endpoint={_models.Endpoint};Page Reading Model={MockModelServer.VisionModel}";

    public async ValueTask DisposeAsync()
    {
        await _models.DisposeAsync();
        await Store.DisposeAsync();
        _folder.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task What_only_a_picture_says_is_found_and_the_own_words_of_a_file_stay_as_they_are()
    {
        var before = new Dictionary<string, StoredDocument>();
        await using (var docent = await Store.OpenAsync())
        {
            var plain = await docent.Collections.EnsureAsync("plain");
            await plain.Documents.SyncFolderAsync(_folder.Path);
            foreach (var name in new[] { Scan, Mixed, Text }) before[name] = (await plain.Documents.GetAsync(name))!;
        }

        await using var reading = await Store.OpenAsync(Reading);
        var c = await reading.Collections.EnsureAsync("c");
        var synced = await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal((4, 0, 3L), (synced.PagesReadFromPictures, synced.NotCovered.Count, synced.Counts.Searchable));
        Assert.Contains("4 pages read from pictures", synced.ToString());
        Assert.Equal(4, _models.Pictures);

        var found = (await c.Documents.SearchAsync("부품 창고 문은 밤 열 시에 잠근다", top: 1)).Passages[0];
        Assert.Equal((Scan, 3, MockModelServer.VisionModel), (found.Document.Name, found.Page, found.ReadBy));
        Assert.Contains("부품 창고 문은 밤 열 시에 잠근다.", found.Text);
        Assert.Equal("page 3 · read from a picture by mock-vision", found.Place);
        Assert.Contains("check the page", found.ToString());
        var again = (await c.Documents.ReadAsync(found.Location)).Passage;
        Assert.Equal((found.Text, found.ReadBy), (again.Text, again.ReadBy));

        var scan = (await c.Documents.GetAsync(Scan))!;
        Assert.Equal((null, true), (scan.Info.Reason, scan.Info.IsReadable));
        Assert.Contains("3 of 3 pages read from pictures by mock-vision", scan.Info.ToString());
        Assert.All(scan.Passages, p => Assert.Equal(scan.Text[p.Start..p.End], p.Text));

        var (mixed, own) = ((await c.Documents.GetAsync(Mixed))!, before[Mixed]);
        Assert.Equal("partial", own.Info.Reason);
        Assert.Equal([2], own.Info.Pages!.Unread);
        Assert.StartsWith(own.Text, mixed.Text);
        Assert.Equal(own.Passages.Select(p => (p.Text, p.Page, p.Start, p.End, string.Join('>', p.Headings))), mixed.Passages.Where(p => p.ReadBy is null).Select(p => (p.Text, p.Page, p.Start, p.End, string.Join('>', p.Headings))));
        Assert.Equal([2], mixed.Passages.Where(p => p.ReadBy is not null).Select(p => p.Page!.Value).Distinct());

        var text = (await c.Documents.GetAsync(Text))!;
        Assert.Equal(before[Text].Text, text.Text);
        Assert.Equal(0, text.Info.Pages!.FromPictures);
    }

    [Fact]
    public async Task A_model_that_comes_later_is_shown_only_what_was_not_read_and_another_model_only_the_pictures()
    {
        await using (var docent = await Store.OpenAsync())
        {
            var c = await docent.Collections.EnsureAsync("c");
            var first = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal(["partial", "no_text"], [Reason(first, Mixed), Reason(first, Scan)]);
        }

        await using (var docent = await Store.OpenAsync(Reading))
        {
            var c = await docent.Collections.GetAsync("c");
            Assert.Equal([Scan, Mixed], (await c.Documents.PreviewFolderAsync(_folder.Path)).Changes.Where(p => p.Outcome == DocumentOutcome.Changed).Select(p => p.Name));
            var second = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal((2, 4, 2, 0), (second.FilesRead, second.PagesReadFromPictures, second.Changed, second.NotCovered.Count));
            var third = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal((0, 0, 3), (third.FilesRead, third.PagesReadFromPictures, third.Unchanged));

            // Compared by content, a file is opened, and its pages are not shown again.
            var compared = await c.Documents.SyncFolderAsync(_folder.Path, new FolderSyncOptions { CompareContents = true });
            Assert.Equal((3, 0), (compared.FilesRead, compared.PagesReadFromPictures));
        }

        Assert.Equal(4, _models.Pictures);
        await using (var docent = await Store.OpenAsync(Reading.Replace("Model=mock-vision", "Model=mock-vision-2", StringComparison.Ordinal)))
        {
            var c = await docent.Collections.GetAsync("c");
            var other = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal((2, 4), (other.FilesRead, other.PagesReadFromPictures));
            Assert.Equal("mock-vision-2", (await c.Documents.SearchAsync("컨베이어 벨트의 장력", top: 1)).Passages[0].ReadBy);
        }

        // Without a model what was read stays.
        await using (var docent = await Store.OpenAsync())
        {
            var c = await docent.Collections.GetAsync("c");
            Assert.Equal(3, (await c.Documents.SyncFolderAsync(_folder.Path)).Unchanged);
            Assert.Equal("mock-vision-2", (await c.Documents.SearchAsync("컨베이어 벨트의 장력", top: 1)).Passages[0].ReadBy);
        }
    }

    [Fact]
    public async Task A_page_that_fails_is_named_with_its_cause_and_only_it_is_tried_again()
    {
        _models.Blunders = text => text.StartsWith("밸브", StringComparison.Ordinal) ? new Blunder(Status: 400)
            : text.StartsWith("점검", StringComparison.Ordinal) ? new Blunder(text, Delay: TimeSpan.FromMinutes(2))
            : text.StartsWith("이상", StringComparison.Ordinal) ? new Blunder(string.Concat(Enumerable.Repeat("새는 곳을 찾으면 알린다.\n", 60)))
            : new Blunder("NO TEXT");
        await using var docent = await Store.OpenAsync(Reading + ";Page Reading Timeout=10");
        var c = await docent.Collections.EnsureAsync("c");
        var synced = await c.Documents.SyncFolderAsync(_folder.Path);
        var scan = synced.NotCovered.Single();
        Assert.Equal((Scan, "pictures_not_read"), (scan.Name, scan.Reason));
        Assert.Equal([1, 2, 3], scan.Pages!.Unread);
        Assert.Contains("page 1 could not be read from its picture: the model's server answered HTTP 400", scan.Detail);
        Assert.Contains("page 2 could not be read from its picture: the model did not answer in 10 s", scan.Detail);
        Assert.Contains("page 3 could not be read from its picture: the model repeated itself instead of reading on", scan.Detail);
        Assert.Contains($"{Scan} (pictures_not_read)", (await c.Documents.SearchAsync("오븐 온도")).Explanation.ToString());

        _models.Blunders = text => text.StartsWith("이상", StringComparison.Ordinal) ? new Blunder("") : null;
        var shown = _models.Pictures;
        synced = await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal((1, 3), (synced.FilesRead, _models.Pictures - shown));
        scan = synced.NotCovered.Single();
        Assert.Equal(("partial", "page 3 could not be read from its picture: the model gave an empty answer"), (scan.Reason, scan.Detail));
        Assert.Contains($"{Scan} page 3 (partial)", (await c.Documents.SearchAsync("오븐 온도")).Explanation.ToString());

        _models.Blunders = null;
        shown = _models.Pictures;
        synced = await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal((1, 1, 0), (_models.Pictures - shown, synced.PagesReadFromPictures, synced.NotCovered.Count));
    }

    [Fact]
    public async Task A_file_put_again_asks_only_for_the_page_that_failed()
    {
        _models.Blunders = text => text.StartsWith("점검", StringComparison.Ordinal) ? new Blunder(Status: 400) : null;
        await using var docent = await Store.OpenAsync(Reading);
        var c = await docent.Collections.EnsureAsync("c");
        var content = await File.ReadAllBytesAsync(_folder.At(Scan));
        var document = (await c.Documents.PutAsync("a.pdf", content)).Document;
        Assert.Equal(("partial", 1), (document.Reason, document.Pages!.Unread.Count));

        _models.Blunders = null;
        var shown = _models.Pictures;
        document = (await c.Documents.PutAsync("a.pdf", content)).Document;
        Assert.Equal((null, 0, 1), (document.Reason, document.Pages!.Unread.Count, _models.Pictures - shown));
    }

    [Fact]
    public async Task Pages_beyond_the_limit_are_named_and_a_higher_limit_reads_them()
    {
        await using (var docent = await Store.OpenAsync(Reading + ";Page Reading Limit=1"))
        {
            var c = await docent.Collections.EnsureAsync("c");
            var synced = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal("pages 2-3 were not read from their pictures: the limit is 1 pages in a document", synced.NotCovered.Single().Detail);
            Assert.Equal(0, (await c.Documents.SyncFolderAsync(_folder.Path)).FilesRead);
        }

        await using (var docent = await Store.OpenAsync(Reading))
        {
            var c = await docent.Collections.GetAsync("c");
            var synced = await c.Documents.SyncFolderAsync(_folder.Path);
            Assert.Equal((1, 2, 0), (synced.FilesRead, synced.PagesReadFromPictures, synced.NotCovered.Count));
        }
    }

    [Fact]
    public async Task Words_from_pictures_go_with_the_document_and_a_file_put_by_itself_is_read_too()
    {
        await using var docent = await Store.OpenAsync(Reading);
        var c = await docent.Collections.EnsureAsync("c");
        var content = await File.ReadAllBytesAsync(_folder.At(Scan));
        await c.Documents.PutAsync("a.pdf", content);
        await c.Documents.PutAsync("b.pdf", content);
        Assert.Equal(3, _models.Pictures);
        Assert.Equal(["a.pdf", "b.pdf"], (await c.Documents.SearchAsync("주황색 꼬리표", top: 2)).Passages.Select(p => p.Document.Name).Order());

        await c.Documents.DeleteAsync("a.pdf");
        await c.Documents.PutAsync("b.pdf", content);
        Assert.Equal(3, _models.Pictures);
        await c.Documents.PutAsync("b.pdf", await File.ReadAllBytesAsync(_folder.At(Text)));
        await c.Documents.PutAsync("b.pdf", content);
        Assert.Equal(6, _models.Pictures);
    }

    [Theory]
    [InlineData("Page Reading Model=x", "missing_connection_item", "Page Reading")]
    [InlineData("Page Reading=paper", "invalid_connection_item", "Page Reading")]
    [InlineData("Page Reading=local", "missing_connection_item", "Page Reading Model")]
    [InlineData("Page Reading=local;Page Reading Model=/nowhere", "page_reading_model_not_found", "Page Reading Model")]
    [InlineData("Page Reading=local;Page Reading Model=x;Page Reading Key=k", "invalid_connection_item", "Page Reading Key")]
    [InlineData("Page Reading=openai;Page Reading Model=x", "missing_connection_item", "Page Reading Endpoint")]
    [InlineData("Page Reading=openai;Page Reading Endpoint=here;Page Reading Model=x", "invalid_connection_item", "Page Reading Endpoint")]
    [InlineData("Page Reading=openai;Page Reading Endpoint=http://127.0.0.1:1/v1", "missing_connection_item", "Page Reading Model")]
    [InlineData("Page Reading=openai;Page Reading Endpoint=http://127.0.0.1:1/v1;Page Reading Model=x;Page Reading Limit=0", "invalid_connection_item", "Page Reading Limit")]
    [InlineData("Page Reading=openai;Page Reading Endpoint={0}x;Page Reading Model=x;Page Reading Key=secret-key", "page_reading_endpoint_wrong", "Page Reading Endpoint")]
    [InlineData("Page Reading=openai;Page Reading Endpoint={0};Page Reading Model=x;Page Reading Key=wrong-key", "page_reading_key_refused", "Page Reading Key")]
    public async Task What_is_wrong_in_the_connection_string_is_named(string items, string rule, string subject)
    {
        _models.Key = "secret-key";
        var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync($"{Store.Deterministic};{items.Replace("{0}", _models.Endpoint, StringComparison.Ordinal)}"));
        Assert.Equal((rule, subject), (refusal.Rule, refusal.Subject));
        Assert.DoesNotContain("-key", refusal.ToString());
    }

    [Fact]
    public async Task A_folder_that_lacks_a_part_of_the_model_is_refused_by_the_name_of_the_file()
    {
        _folder.Write("ocr/det.onnx", "x");
        _folder.Write("ocr/dict.txt", "x");
        var refusal = await Assert.ThrowsAsync<DocentException>(() => Store.OpenAsync($"{Store.Deterministic};Page Reading=local;Page Reading Model={_folder.At("ocr")}"));
        Assert.Equal("page_reading_model_incomplete", refusal.Rule);
        Assert.StartsWith("rec.onnx is not in the folder", refusal.Message);
    }

    [Fact]
    public async Task A_server_that_is_away_costs_the_pictures_and_nothing_else()
    {
        await using var docent = await Store.OpenAsync($"{Store.Deterministic};Page Reading=openai;Page Reading Endpoint=http://127.0.0.1:1/v1;Page Reading Model=x");
        var c = await docent.Collections.EnsureAsync("c");
        var synced = await c.Documents.SyncFolderAsync(_folder.Path);
        Assert.Equal(2, synced.Counts.Searchable);
        Assert.All(synced.NotCovered, d => Assert.Contains("the server that 'Page Reading Endpoint' names did not answer", d.Detail));
    }

    private static string? Reason(FolderSyncResult synced, string name) => synced.Changes.Single(c => c.Document.Name == name).Document.Reason;

    private static string Hash(byte[] png) => Convert.ToHexString(SHA256.HashData(png));

    /// <summary>What each picture says: the page of the manuscript that it was made from.</summary>
    private static async Task<Dictionary<string, string>> SeeAsync()
    {
        var seen = new Dictionary<string, string>();
        foreach (var name in new[] { Scan, Mixed })
        {
            using var pictures = new FileReading().Draw(name, await File.ReadAllBytesAsync(Path.Combine(SampleDocuments.Root, "pictures", name)));
            var pages = File.ReadAllText(Path.Combine(SampleDocuments.Root, "manuscripts", Path.ChangeExtension(name, ".txt"))).Split("[page]");
            for (var page = 1; page <= pages.Length; page++)
                seen[Hash((await pictures.DrawAsync(page, default)).Png!)] = string.Join('\n', pages[page - 1].Trim().Split('\n').Select(l => l.TrimStart('#').Trim().Trim('|').Replace("|", " | ", StringComparison.Ordinal)));
        }

        return seen;
    }
}

/// <summary>A model that lost its place is told from a page that repeats itself.</summary>
public sealed class LoopTests
{
    [Theory]
    [InlineData("새는 곳을 찾으면 알린다.\n", 30, true)]
    [InlineData("the ", 100, true)]
    [InlineData("-", 500, false)]
    [InlineData(". ", 300, false)]
    [InlineData("0 | 0 | 0\n", 60, false)]
    [InlineData("해당 없음\n", 8, false)]
    public void Only_words_that_come_again_and_again_are_a_loop(string unit, int times, bool isLoop) =>
        Assert.Equal(isLoop, HttpPageReader.IsLoop("점검표 1쪽\n" + string.Concat(Enumerable.Repeat(unit, times)) + "끝"));
}
