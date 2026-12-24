#:project ../../src/Docent/Docent.csproj
#:project ../../src/Docent.Embedding.Local/Docent.Embedding.Local.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

// Loads a set into a docent instance and writes what its searches return. Scoring is score.py's work.
//   dotnet run bench.cs -- <set> <label> "<connection string without Data Source>" [runs] [folder]
// runs: a comma-separated choice of top10,top10b,top50,top100 (public API) and legs (both legs from inside, raw scores); all by default.
// folder: where the runs go under data/, «runs» by default.
// Writes data/<folder>/<set>.<label>.<run>.tsv. Loading and every run go on where they stopped; delete a file to measure it again.
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Docent;

var (set, label, connection) = (args[0], args[1], args[2]);
var wanted = args.Length > 3 ? args[3].Split(',') : ["top10", "top10b", "top50", "top100", "legs"];
var data = Path.Combine(Environment.CurrentDirectory, "data");
var source = Path.Combine(data, set == "exact-id" ? "autorag-ko" : set);
var corpus = Read(Path.Combine(source, "corpus.jsonl")).Select(e => (Id: e.GetProperty("id").GetString()!, Text: e.GetProperty("text").GetString()!)).ToList();
var queries = Read(Path.Combine(source, "queries.jsonl")).Select(e => (Id: e.GetProperty("id").GetString()!, Text: e.GetProperty("text").GetString()!)).ToList();
if (set == "exact-id") (corpus, queries) = ExactId.Build(corpus, queries, Path.Combine(data, "exact-id"), [.. Read(Path.Combine(source, "qrels.jsonl")).Select(e => (e.GetProperty("query").GetString()!, e.GetProperty("doc").GetString()!, e.GetProperty("grade").GetInt32()))]);

var place = Path.Combine(data, "instances", $"{set}.{label}");
var runs = Directory.CreateDirectory(Path.Combine(data, args.Length > 4 ? args[4] : "runs")).FullName;
await using var docent = await DocentClient.OpenAsync($"Data Source={place};{connection}");
var collection = await docent.Collections.EnsureAsync("bench");
Console.WriteLine($"{set} · {label} · {docent.EmbeddingSpace} · {corpus.Count} passages · {queries.Count} queries");

// Putting a record that is already there as it is changes nothing, so an interrupted load goes on where it stopped.
var clock = Stopwatch.StartNew();
var done = 0;
foreach (var batch in corpus.Chunk(500))
{
    var results = await collection.PutAsync(batch.Select(c => new DocentRecord(c.Id, c.Text)));
    if (results.FirstOrDefault(r => r.Index != IndexState.Current) is { } behind) throw new InvalidOperationException($"not searchable: {behind}");
    done += batch.Length;
    if (done % 5000 == 0 || done == corpus.Count) Console.WriteLine($"  {done} loaded · {done / clock.Elapsed.TotalSeconds:F0}/s");
}

await File.WriteAllLinesAsync(Path.Combine(runs, $"{set}.queries.tsv"), queries.Select(q => $"{q.Id}\t{q.Text.ReplaceLineEndings(" ").Replace('\t', ' ')}"));

foreach (var (name, top) in new[] { ("top10", 10), ("top10b", 10), ("top50", 50), ("top100", 100) })
{
    if (!wanted.Contains(name)) continue;
    var (run, left) = GoOn(name);
    await using var _ = run;
    var times = new List<double>();
    foreach (var query in left)
    {
        clock.Restart();
        var found = await collection.SearchAsync(query.Text, top);
        times.Add(clock.Elapsed.TotalMilliseconds);
        for (var i = 0; i < found.Hits.Count; i++) run.WriteLine($"{query.Id}\t{i + 1}\t{found.Hits[i].Id}\t{found.Hits[i].Score.ToString("R", CultureInfo.InvariantCulture)}");
        run.Flush();
    }

    times.Sort();
    if (times.Count > 0) Console.WriteLine($"  {name}: median {times[times.Count / 2]:F0} ms · p95 {times[(int)(times.Count * 0.95)]:F0} ms");
}

// The public API has no way to turn a leg off, and none is made for measuring: the legs are read from inside.
if (wanted.Contains("legs"))
{
    var (run, left) = GoOn("legs");
    await using var _ = run;
    var core = Property(Field(collection, "_instance"), "Core");
    var uid = (string)Property(Field(collection, "_row"), "Uid");
    var (index, embedder) = (Field(core, "<index>P"), Field(core, "<embedder>P"));
    var contract = index.GetType().Assembly.GetType("Docent.Core.ISearchIndex")!;
    var kind = Enum.Parse(index.GetType().Assembly.GetType("Docent.Core.ItemKind")!, "Record");
    foreach (var query in left)
    {
        var vector = await (Task<float[]>)embedder.GetType().Assembly.GetType("Docent.Core.IEmbedder", false).OrFrom(index)!.GetMethod("EmbedQueryAsync")!.Invoke(embedder, [query.Text, CancellationToken.None])!;
        var search = (Task)contract.GetMethod("SearchAsync")!.Invoke(index, [kind, uid, query.Text, vector, null, null, 400, CancellationToken.None])!;
        await search;
        var legs = Property(search, "Result");
        foreach (var leg in new[] { "Vector", "Keyword" })
        {
            var rank = 0;
            foreach (var candidate in (System.Collections.IEnumerable)Property(legs, leg))
                run.WriteLine($"{query.Id}\t{leg[0]}\t{++rank}\t{Property(candidate, "Id")}\t{((double)Property(candidate, "Score")).ToString("R", CultureInfo.InvariantCulture)}");
        }

        run.Flush();
    }
}

// The last question in an unfinished file may have been cut short, so it is asked again.
(StreamWriter Run, List<(string Id, string Text)> Left) GoOn(string name)
{
    var path = Path.Combine(runs, $"{set}.{label}.{name}.tsv");
    var before = File.Exists(path) ? File.ReadAllLines(path) : [];
    var asked = before.Select(line => line.Split('\t')[0]).Distinct().ToList();
    if (asked.Count == queries.Count) return (new StreamWriter(path, append: true), []);
    if (asked.Count > 0) asked.RemoveAt(asked.Count - 1);
    File.WriteAllLines(path, before.Where(line => asked.Contains(line.Split('\t')[0])));
    return (new StreamWriter(path, append: true), [.. queries.Where(q => !asked.Contains(q.Id))]);
}

static IEnumerable<JsonElement> Read(string path) => File.ReadLines(path).Select(line => JsonDocument.Parse(line).RootElement);
static object Field(object of, string name) => of.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(of)!;
static object Property(object of, string name) => of.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(of)!;

static class Types
{
    public static Type? OrFrom(this Type? type, object of) => type ?? of.GetType().Assembly.GetType("Docent.Core.IEmbedder");
}

/// <summary>
/// An invented identifier written once into each of 100 passages, always the same ones. It shows whether what only one leg
/// finds survives being put together with the other leg; it is no set of questions people ask. «id»: the identifier alone; «idtopic»: with another
/// passage's opening words; «idq»: with a question about another passage.
/// </summary>
static class ExactId
{
    private const int Count = 100, Seed = 20261022;

    public static (List<(string, string)>, List<(string, string)>) Build(List<(string Id, string Text)> corpus, List<(string Id, string Text)> asked, string folder, List<(string Query, string Doc, int Grade)> judged)
    {
        var rng = new Random(Seed);
        var shuffled = corpus.Where(c => c.Text.Length >= 300).OrderBy(c => c.Id, StringComparer.Ordinal).ToList().OrderBy(_ => rng.Next()).ToList();
        var (anchors, topics) = (shuffled.Take(Count).ToList(), shuffled.Skip(Count).Take(Count).ToList());
        var anchorIds = anchors.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var (rewritten, used) = (new Dictionary<string, string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        var (queries, qrels) = (new List<(string Id, string Text)>(), new List<(string, string)>());
        var identifiers = new List<string>();
        for (var i = 0; i < Count; i++)
        {
            string identifier;
            do identifier = Make(rng); while (!used.Add(identifier));
            identifiers.Add(identifier);
            rewritten[anchors[i].Id] = Insert(anchors[i].Text, identifier);
            queries.Add(($"id-{i:D3}", identifier));
            queries.Add(($"idtopic-{i:D3}", $"{identifier} {string.Join(' ', topics[i].Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8))}"));
            qrels.Add(($"id-{i:D3}", anchors[i].Id));
            qrels.Add(($"idtopic-{i:D3}", anchors[i].Id));
        }

        var order = new Random(Seed + 1);
        var texts = asked.ToDictionary(q => q.Id, q => q.Text, StringComparer.Ordinal);
        var questions = judged.Where(j => j.Grade > 0 && !anchorIds.Contains(j.Doc) && texts.ContainsKey(j.Query))
            .GroupBy(j => j.Doc, StringComparer.Ordinal).Select(g => g.OrderBy(j => j.Query, StringComparer.Ordinal).First())
            .OrderBy(j => j.Doc, StringComparer.Ordinal).ToList().OrderBy(_ => order.Next()).Take(Count).ToList();
        for (var i = 0; i < questions.Count; i++)
        {
            queries.Add(($"idq-{i:D3}", $"{identifiers[i]} {texts[questions[i].Query]}"));
            qrels.Add(($"idq-{i:D3}", anchors[i].Id));
        }

        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, "qrels.jsonl"), qrels.Select(q => JsonSerializer.Serialize(new { query = q.Item1, doc = q.Item2, grade = 1 })));
        return ([.. corpus.Select(c => (c.Id, rewritten.GetValueOrDefault(c.Id, c.Text)))], queries);
    }

    private static string Make(Random rng)
    {
        const string consonants = "bdfghklmnprstvz", vowels = "aeiou", code = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var word = char.ToUpperInvariant(consonants[rng.Next(consonants.Length)]).ToString();
        for (var k = 0; k < 4; k++)
        {
            word += vowels[rng.Next(vowels.Length)];
            word += consonants[rng.Next(consonants.Length)];
        }

        word += '-';
        for (var k = 0; k < 6; k++) word += code[rng.Next(code.Length)];
        return word;
    }

    private static string Insert(string text, string identifier)
    {
        var cut = text.IndexOfAny(['.', '?', '!', '다'], Math.Min(40, text.Length - 1));
        if (cut is < 0 or > 200) cut = Math.Min(120, text.Length - 1);
        return $"{text[..(cut + 1)]} (관리 번호 {identifier}){text[(cut + 1)..]}";
    }
}
