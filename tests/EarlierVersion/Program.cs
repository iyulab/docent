using Docent;

// Arguments: a connection string, and a folder to synchronize. What is made here is what EarlierVersionTests expects.
await using var docent = await DocentClient.OpenAsync(args[0]);

var notes = await docent.Collections.EnsureAsync("notes", c => c
    .Attribute("who", AttributeType.String)
    .Attribute("when", AttributeType.Date)
    .Attribute("tags", AttributeType.String, multi: true));
await notes.PutAsync(
[
    new DocentRecord("budget", "The draft of the budget")
    {
        Attributes = { ["who"] = "kim", ["when"] = "2026-04-12T09:00:00+09:00", ["tags"] = new[] { "money", "quarter" } },
        Anchor = Anchor.Parse("""{"kind":"time","start":7.23e2,"end":2461}"""),
    },
    new DocentRecord("oven", "경화 오븐의 온도를 점검한다") { Attributes = { ["who"] = "lee" } },
    new DocentRecord("gone", "A record that was deleted"),
]);
await notes.PutAsync(new DocentRecord("budget", "The budget was approved")
{
    Attributes = { ["who"] = "kim", ["when"] = "2026-04-12T09:00:00+09:00", ["tags"] = new[] { "money", "quarter" } },
    Anchor = Anchor.Parse("""{"kind":"time","start":7.23e2,"end":2461}"""),
});
await notes.DeleteAsync("gone");

var synced = await notes.Documents.SyncFolderAsync(args[1]);
Console.WriteLine(synced);
return synced.Problem is null ? 0 : 1;
