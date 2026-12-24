using System.Diagnostics;
using System.Reflection;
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

    /// <summary>The versions the project file lists.</summary>
    public static TheoryData<string> Versions { get; } =
        [.. typeof(EarlierVersionTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "EarlierVersions").Value!.Split(';')];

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
