using System.Diagnostics;
using System.Reflection;
using Docent.Quickstart;
using Xunit;

namespace Docent.Tests;

public sealed class SqliteEarlierVersions : EarlierVersionTests
{
    protected override Store Store { get; } = new SqliteStore();
}

public sealed class PostgresEarlierVersions(PostgresServer server) : EarlierVersionTests
{
    protected override Store Store { get; } = new PostgresStore(server);
}

/// <summary>An instance made by a published version is opened, searched and changed by this one. The published packages make it, in a process of their own.</summary>
public abstract class EarlierVersionTests : IAsyncLifetime
{
    private readonly TemporaryFolder _folder = new();

    protected abstract Store Store { get; }

    private static readonly string[] Listed =
        typeof(EarlierVersionTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "EarlierVersions").Value!.Split(';');

    /// <summary>The versions the project file lists.</summary>
    public static TheoryData<string> Versions { get; } = [.. Listed];

    /// <summary>0.6.0 was the first to read pictures, workbooks and presentations, and to search a passage with the headings above it.</summary>
    public static TheoryData<string> VersionsWithoutHeadingsInSearch { get; } = [.. Listed.Where(v => Version.Parse(v) < new Version(0, 6, 0))];

    public static TheoryData<string> VersionsWithHeadingsInSearch { get; } = [.. Listed.Where(v => Version.Parse(v) >= new Version(0, 6, 0))];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        _folder.Dispose();
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Its_records_are_found_and_can_be_changed(string version)
    {
        await MakeAsync(version);
        await using var docent = await Store.OpenAsync();

        // Earlier versions left what was replaced or deleted in the files.
        for (var i = 0; Store is SqliteStore files && (files.Holds("draft") || files.Holds("was deleted")); i++)
        {
            Assert.True(i < 100, "Deleted text is still in the files.");
            await Task.Delay(100);
        }

        var notes = await docent.Collections.GetAsync("notes");

        Assert.Equal(["who (string)", "when (date)", "tags (string, multi)"], notes.Attributes.Select(a => a.ToString()));
        Assert.True((await docent.SyncStatusAsync()).IsInSync);
        var budget = (await notes.SearchAsync("budget approved")).Hits[0];
        Assert.Equal(("budget", 2, "The budget was approved"), (budget.Id, budget.Version, budget.Text));
        Assert.Equal("""{"kind":"time","start":7.23e2,"end":2461}""", budget.Anchor!.Json);
        Assert.Equal(new DateTimeOffset(2026, 4, 12, 0, 0, 0, TimeSpan.Zero), budget.Record.Attributes["when"]);
        Assert.Equal(["budget"], await IdsAsync(notes, new() { ["tags"] = new[] { "money", "quarter" } }));
        Assert.Equal(["budget", "oven"], await IdsAsync(notes, []));

        // The same content is still the same, and a change replaces what the earlier version wrote.
        var same = await notes.PutAsync(new DocentRecord("oven", "경화 오븐의 온도를 점검한다") { Attributes = { ["who"] = "lee" } });
        Assert.Equal((1, PutOutcome.Unchanged, IndexState.Current), (same.Version, same.Outcome, same.Index));
        var changed = await notes.PutAsync(new DocentRecord("oven", "건조로의 습도를 점검한다") { Attributes = { ["who"] = "park" } });
        Assert.Equal((2, PutOutcome.Replaced, IndexState.Current), (changed.Version, changed.Outcome, changed.Index));
        Assert.Empty(await IdsAsync(notes, new() { ["who"] = "lee" }));
        Assert.Equal(["oven"], await IdsAsync(notes, new() { ["who"] = "park" }));
        await notes.PutAsync(new DocentRecord("oven", "건조로의 습도를 점검한다") { Attributes = { ["who"] = "park" }, SearchText = "warehouse" });
        var hinted = (await notes.SearchAsync("warehouse")).Hits.Single(h => h.Id == "oven");
        Assert.Equal(("건조로의 습도를 점검한다", "warehouse"), (hinted.Text, hinted.Record.SearchText));
        Assert.True(await notes.DeleteAsync("budget"));
        Assert.Equal(["oven"], await IdsAsync(notes, []));

        await docent.Collections.DeleteAsync("notes", confirm: "notes");
        Assert.True((await docent.SyncStatusAsync()).IsInSync);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Its_documents_are_found_and_stay_in_step_with_their_folder(string version)
    {
        _folder.Write("oven.md", "# 설비\n\n## 경화\n\n오븐 온도를 네 시간 유지한다.\n");
        _folder.Write("trip.txt", "출장 숙박비의 한도를 정한다.");
        await MakeAsync(version);
        await using var docent = await Store.OpenAsync();
        var documents = (await docent.Collections.GetAsync("notes")).Documents;

        var found = (await documents.SearchAsync("오븐 온도", top: 1)).Passages[0];
        Assert.Equal(("oven.md", "설비 > 경화"), (found.Document.Name, string.Join(" > ", found.Headings)));
        Assert.Equal(found.Text, (await documents.ReadAsync(found.Location)).Passage.Text);

        _folder.Write("trip.txt", "교육비의 한도를 정한다.");
        var synced = await documents.SyncFolderAsync(_folder.Path);

        Assert.Null(synced.Problem);
        Assert.Equal((0, 1, 0), (synced.Added, synced.Changed, synced.Removed));
        Assert.Equal((2, 0), (synced.Counts.Searchable, synced.Counts.Lagging));
        Assert.Contains("교육비", (await documents.SearchAsync("교육비", top: 1)).Passages[0].Text);
        Assert.DoesNotContain((await documents.SearchAsync("출장 숙박비", 50)).Passages, p => p.Text.Contains("출장"));
    }

    [Theory]
    [MemberData(nameof(VersionsWithHeadingsInSearch))]
    public async Task What_it_read_as_this_version_does_is_not_embedded_again(string version)
    {
        _folder.Write("press.md", "# 프레스\n\n이 글은 한 주의 일을 적은 것이다.\n\n## 교체한 부품\n\n부품을 새것으로 갈았다.\n");
        foreach (var name in new[] { "readable/공정/mold-check.docx", "sheets/valves-2026.xlsx", "slides/curing-training.pptx" })
        {
            File.Copy(Path.Combine(SampleDocuments.Root, name), _folder.At(Path.GetFileName(name)));
            _folder.Age(Path.GetFileName(name));
        }

        await MakeAsync(version);
        await using var docent = await Store.OpenAsync();
        var documents = (await docent.Collections.GetAsync("notes")).Documents;

        Assert.Equal("교체한 부품\n부품을 새것으로 갈았다.", (await documents.SearchAsync("프레스 교체한 부품", top: 1)).Passages[0].Text);
        Assert.Equal("예비품", (await documents.SearchAsync("PTFE 재고", top: 1)).Passages[0].Sheet);
        Assert.Equal(2, (await documents.SearchAsync("C-305 172 ℃", top: 1)).Passages[0].Slide);
        var synced = await documents.SyncFolderAsync(_folder.Path);
        Assert.Equal((4L, 0), (synced.Counts.Searchable, synced.PassagesEmbedded));
    }

    [Theory]
    [MemberData(nameof(VersionsWithoutHeadingsInSearch))]
    public async Task What_it_could_not_read_is_filled_in_and_only_what_stands_under_further_headings_is_embedded_again(string version)
    {
        _folder.Write("oven.md", "# 설비\n\n## 경화\n\n오븐 온도를 네 시간 유지한다.\n");
        _folder.Write("press.md", "# 프레스\n\n이 글은 한 주의 일을 적은 것이다.\n\n## 교체한 부품\n\n부품을 새것으로 갈았다.\n");
        foreach (var name in new[] { "readable/공정/mold-check.docx", "pictures/inspection-scan.pdf", "sheets/valves-2026.xlsx", "slides/curing-training.pptx" })
        {
            File.Copy(Path.Combine(SampleDocuments.Root, name), _folder.At(Path.GetFileName(name)));
            _folder.Age(Path.GetFileName(name));
        }

        await MakeAsync(version);
        await using var models = MockModelServer.Start();
        models.Sight = _ => Task.FromResult("경보가 울리면 붉은 단추를 누른다.");
        await using var docent = await Store.OpenAsync($"{Store.Deterministic};Page Reading=openai;Page Reading Endpoint={models.Endpoint};Page Reading Model={MockModelServer.VisionModel}");
        var documents = (await docent.Collections.GetAsync("notes")).Documents;
        Assert.Equal(["inspection-scan.pdf", "curing-training.pptx", "valves-2026.xlsx"], (await documents.ListAsync()).Where(d => !d.IsReadable).Select(d => d.Name).OrderBy(n => n[0] == 'i' ? 0 : n[0]));
        var before = (await documents.GetAsync("oven.md"))!;
        var press = (await documents.GetAsync("press.md"))!;
        var check = (await documents.GetAsync("mold-check.docx"))!;

        var synced = await documents.SyncFolderAsync(_folder.Path);

        Assert.Equal((6L, 4), (synced.Counts.Searchable, synced.PagesReadFromPictures));
        Assert.Equal(["curing-training.pptx", "inspection-scan.pdf", "mold-check.docx", "press.md", "valves-2026.xlsx"], synced.Changes.Where(c => c.Outcome == DocumentOutcome.Changed).Select(c => c.Document.Name).Order(StringComparer.Ordinal));
        var after = (await documents.GetAsync("oven.md"))!;
        Assert.Equal((before.Info.Version, before.Text), (after.Info.Version, after.Text));
        // Earlier versions did not search a passage with the headings above it. The words that are quoted stay the same.
        foreach (var old in new[] { press, check })
        {
            var told = (await documents.GetAsync(old.Info.Name))!;
            Assert.Equal((old.Info.Version + 1, old.Text), (told.Info.Version, told.Text));
            Assert.Equal(old.Passages.Select(p => p.Text), told.Passages.Select(p => p.Text));
            Assert.Contains(told.Passages, p => p.Headings.Count > 0);
        }

        Assert.Equal("교체한 부품\n부품을 새것으로 갈았다.", (await documents.SearchAsync("프레스 교체한 부품", top: 1)).Passages[0].Text);
        Assert.Equal(synced.Changes.Where(c => c.Outcome == DocumentOutcome.Changed).Sum(c => c.Document.Passages), synced.PassagesEmbedded);
        Assert.Equal("예비품", (await documents.SearchAsync("PTFE 재고", top: 1)).Passages[0].Sheet);
        Assert.Equal(2, (await documents.SearchAsync("C-305 172 ℃", top: 1)).Passages[0].Slide);
        Assert.Equal(0, (await documents.SyncFolderAsync(_folder.Path)).PassagesEmbedded);
    }

    private static async Task<IEnumerable<string>> IdsAsync(DocentCollection notes, Dictionary<string, object> where) =>
        (await notes.SearchAsync("budget", 50, where)).Hits.Select(h => h.Id).Order(StringComparer.Ordinal);

    private async Task MakeAsync(string version)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "earlier", version, "EarlierVersion.dll"));
        start.ArgumentList.Add($"{await Store.PlaceAsync()};{Store.Deterministic}");
        start.ArgumentList.Add(_folder.Path);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"docent {version} could not make the instance:\n{await output}\n{await errors}");
    }
}
