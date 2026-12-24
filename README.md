# docent

A document knowledge layer for .NET. Put a folder of files or your own records in, and find them again together with their grounds: the text as it stands in the source, and the place it came from.

docent works like a database. You open an instance with a connection string, declare your own collections, and use it. The instance keeps its own configuration, so any other program with the connection string sees the same thing. Your code wires up no storage, no search engine and no embedding model.

> Status: early. The API can still change between 0.x versions.

## Quick start

You need the .NET 10 SDK.

```sh
dotnet new console -o hello-docent
dotnet add hello-docent package Docent
dotnet add hello-docent package Docent.Embedding.Local
```

Replace `hello-docent/Program.cs` with:

```csharp
using Docent;

await using var docent = await DocentClient.OpenAsync("Data Source=./docent-data; Embedding=deterministic");

var meetings = await docent.Collections.EnsureAsync("meetings", c => c
    .Attribute("speaker", AttributeType.String)
    .Attribute("held_at", AttributeType.Date)
    .Attribute("tags", AttributeType.String, multi: true));

var puts = await meetings.PutAsync(
[
    new DocentRecord("m-0412", "3분기 예산 검토는 다음 주로 미루고 먼저 인건비 항목을 확인한다.")
    {
        Attributes = { ["speaker"] = "김대리", ["held_at"] = "2026-04-12T09:00:00+09:00", ["tags"] = new[] { "예산", "분기" } },
        Anchor = Anchor.Parse("""{"kind":"time","start":723,"end":2461}"""),
    },
    new DocentRecord("m-0388", "예산 초안을 정리한 결과를 공유했다.")
    {
        Attributes = { ["speaker"] = "이과장", ["tags"] = new[] { "예산" } },
        Anchor = Anchor.Page(7),
    },
    new DocentRecord("m-0395", "점심은 구내식당에서 먹기로 했다.") { Attributes = { ["speaker"] = "김대리" } },
]);
foreach (var put in puts) Console.WriteLine(put);

var result = await meetings.SearchAsync("예산 검토", top: 3);
foreach (var hit in result.Hits) Console.WriteLine(hit);
Console.WriteLine(result.Explanation);
Console.WriteLine(result.Hits[0].Anchor!.Json);
```

Run it with `dotnet run --project hello-docent`:

```
m-0412 v1 created · searchable
m-0388 v1 created · searchable
m-0395 v1 created · searchable
m-0412 (v1) time 00:12:03–00:41:01 — 3분기 예산 검토는 다음 주로 미루고 먼저 인건비 항목을 확인한다.
m-0388 (v1) page 7 — 예산 초안을 정리한 결과를 공유했다.
m-0395 (v1) no anchor — 점심은 구내식당에서 먹기로 했다.
ran: hybrid (vector + keyword) · no rerank · no relevance floor · 3 candidates → 3 after checking against the store · 0 lagging
{"kind":"time","start":723,"end":2461}
```

**When your program uses Entity Framework Core 11**, reference `Microsoft.EntityFrameworkCore.Sqlite` 11 in it as well. docent brings EF Core 10 along for its index, and NuGet raises only the parts your program names. Without the reference the program builds, and `OpenAsync` refuses with `packages_mismatch`.

Run it again and the records are `unchanged`: the same content never raises a version.

A search can be narrowed by the declared attributes. All conditions must hold; several values mean «is one of them», and for a `multi` attribute «has all of them»:

```csharp
var narrowed = await meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["speaker"] = new[] { "김대리", "이과장" }, ["tags"] = "예산" });
```

`SearchRequest.WhereAny` takes conditions of which one value is enough, also for a `multi` attribute: records tagged «예산» or «분기». `SearchRequest.Among` keeps a search to records by ID, or to documents by name, up to 1,000 of them.

### Use a real model

`Embedding=deterministic` needs no model, and compares the characters of texts rather than their meaning. It is meant for tests and for a first try. To search by meaning inside your own process, download a model once:

```csharp
await Docent.Embedding.Local.LocalModel.PrepareAsync("intfloat/multilingual-e5-small", "./models/multilingual-e5-small");
```

and name it in the connection string:

```
Data Source=./docent-data-e5; Embedding=local; Model=./models/multilingual-e5-small
```

The data folder is a new one because an instance keeps the model it was created with: vectors of two models cannot be compared, so docent refuses to mix them. It knows a local model by its weights, so the model's folder may be moved or renamed. Nothing but `PrepareAsync` ever downloads anything; on a machine without a network, copy the model folder and the runtime cache (`PrepareAsync` fills both) from one that has it.

## Files

The package `Docent.Files` reads PDF, Word (`.docx`, `.doc`), Hangul (`.hwpx`, `.hwp`), Markdown and plain text, inside your own process:

```sh
dotnet add hello-docent package Docent.Files
git clone https://github.com/iyulab/docent   # only for the sample documents read below
```

```csharp
var manuals = await docent.Collections.EnsureAsync("manuals", c => c.Attribute("team", AttributeType.String));

Console.WriteLine(await manuals.Documents.SyncFolderAsync("docent/samples/documents/readable"));

var found = await manuals.Documents.SearchAsync("금형 온도", top: 2);
foreach (var hit in found.Hits) Console.WriteLine(hit);
Console.WriteLine(found.Explanation);

var around = await manuals.Documents.ReadAsync(found.Hits[0].Passage.Location, before: 1, after: 1);
```

- **Passages are the source's own words.** Nothing is rewritten, and no marks are added. Each passage has the document's name, its page (PDF) or the path of headings above it, and its range of characters in the text docent keeps. `ReadAsync` gives a passage again with those around it, without the file.
- **PDF has gaps, for now.** A PDF file holds placed letters, not sentences. A word broken over two lines can get a space in the middle, the cells of a table without lines can run together or come apart, and on some pages text that is no table can come out as one. Headings are told by the size of their letters. One that is no larger than the text can be missed, so that what follows stands under the heading before it. The page number does not depend on this. On a page set in two or more columns, parts of the text can come in the wrong order, above all when a column holds a table. The numbers printed at the top or bottom of the pages are left out of the text. Use the document the PDF was made from where you have it.
- **Numbers Word counts by itself are part of the text**, such as «제3조» or «3)»; bullets are not. Numbers that belong to a paragraph style rather than to the paragraph are still missing. Headers and footers are left out of Word and Hangul files.
- **`SyncFolderAsync` keeps a collection in step with a folder.** Run it whenever the folder may have changed: only new and changed files are read, renamed ones follow, and what is gone from the folder is gone from the collection. A folder that suddenly holds no files at all is refused rather than followed (`folder_empty`), because a drive that is not connected looks the same; say `FolderEmptied` when the files are really gone. When only a part of it is missing docent cannot tell: `PreviewFolderAsync` says what a sync would add, change, rename and remove, and changes nothing, so that a scheduled job can stop before too much goes. The folder itself is only read. A run that was interrupted is finished by the next one.
- **What could not be read is said, not hidden.** A scan without text, a password, a damaged file or a kind docent does not read is kept by name with its reason, and every search says so: «nothing found» is never the whole answer when something was left out. Of a PDF with a broken page the other pages are read, and that page is named. A page that shows something but holds no letters, because it is a picture or its letters are drawn as shapes, is named as well. So is a page that a picture covers for the most part, unless the scanner laid the words it read over it: what is typed on such a page is found, words inside the picture are not.

| Reason | Meaning |
|---|---|
| `unsupported` | docent does not read this kind of file. Spreadsheets, slides and HTML are among them. |
| `empty` | The file has no content. |
| `no_text` | There is no text in it, only pictures or nothing. docent does not read text out of pictures. |
| `partial` | Some pages could not be read. The others are found. |
| `encrypted` | A password is needed to open it. |
| `restricted` | Its author locked the text away from other programs. |
| `damaged` | It is not what its name says, or is broken or cut short. |
| `too_large` | It is larger than docent can read, about 2 GB. |
| `unreadable_file` | The operating system did not let docent open it. |
| `unreadable_folder` | The operating system did not let docent look into the folder. What lay in it has this reason too. |

`FolderSyncOptions.Attributes` gives each document its attributes from its name and text, and `PutAsync(name, bytes)` takes a single document that is not in a folder. The readers run on Windows x64, macOS, and Linux x64; elsewhere, PDF, Word and Hangul files are `unsupported`.

Hangul files are read by [unhwp](https://www.nuget.org/packages/Unhwp), a component developed with reference to Hancom's published file format: 본 제품은 한글과컴퓨터의 한글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다.

## Connection strings

| Item | Meaning |
|---|---|
| `Data Source` | The folder of a SQLite instance. Created when absent. |
| `Store=postgres` | Keep the instance in PostgreSQL with [pgvector](https://github.com/pgvector/pgvector) instead. `Host`, `Port`, `Database`, `Username`, `Password` and the driver's other items apply. |
| `Schema` | PostgreSQL only: where the instance lives, `docent` by default. Its index sits beside it, in `<schema>_engine`. Several instances can share one database. |
| `Embedding` | `local`, `openai` (any server that speaks the OpenAI embeddings protocol) or `deterministic`. |
| `Model` | `local`: a `.onnx` or `.gguf` file, or a folder that holds one. `openai`: the model's name. |
| `Embedding Endpoint`, `Embedding Key`, `Dimensions` | `openai`: the server's base address, its key if it needs one, and the length of the model's vectors. |
| `Query Prefix`, `Passage Prefix` | `openai`: what the model expects in front of a query and in front of a text that is to be found, as its model card says. Many models find less without it, and docent cannot know it. Quote a value that ends in a space: `Query Prefix="query: "`. The passage prefix is part of the instance: opened with another one, it refuses. A local model brings its own. |
| `Max Text Length`, `Max Batch Size`, `Max Results`, `Max Query Length`, `Max Passage Length` | Limits, fixed when the instance is created. Documents are cut into passages of at most `Max Passage Length` characters (1000 by default), and never longer than the model reads. |

```
Store=postgres; Host=localhost; Database=app; Username=app; Password=…; Embedding=openai; Embedding Endpoint=http://localhost:8080/v1; Model=bge-m3; Dimensions=1024
```

A missing or wrong item stops `OpenAsync` with an error that names it. Secrets stay in the connection string: they are not stored in the instance and do not appear in descriptions or errors.

### PostgreSQL: connections and roles

**An instance opens two connection pools**, one for the store and one for its index, and the driver's `Maximum Pool Size` applies to each. With `Maximum Pool Size=3` a client under load holds six connections. A connection limit on the role has to leave room for both pools.

**The role that opens an instance day to day does not have to own it.** `OpenAsync` creates an instance that is not there yet, and that takes rights an application's role often lacks. To keep the two apart:

1. Have the `vector` extension in the database. A role that may not create extensions cannot add it.
2. Open the instance once with a role that may create schemas in the database. This creates `<schema>` and `<schema>_engine` and everything in them.
3. Grant the application's role what it needs on both schemas:

   ```sql
   GRANT USAGE ON SCHEMA docent, docent_engine TO app;
   GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA docent, docent_engine TO app;
   GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA docent, docent_engine TO app;
   ```

With these the application's role opens the instance, declares collections, puts records and searches; none of that changes the database's structure. Where the instance has not been prepared, or the grants are missing, `OpenAsync` stops with the rule `store_refused` and PostgreSQL's code `42501`.

## What you can rely on

- **Identity and versions.** The same ID replaces a record and raises its version; identical content does not.
- **A closed dictionary of attributes per collection.** An undeclared attribute is refused, in records and in searches. So is a date without an offset. A batch is stored whole or not at all.
- **Anchors come back exactly as sent**, character by character. docent checks that they are well formed and otherwise leaves them alone.
- **The store is the source of truth.** The search index only proposes candidates; texts, attributes, anchors and versions always come from the store, and conditions are checked there.
- **Being behind is shown, not hidden.** A record is stored before it is indexed. When the index or the embedding model cannot follow, the result of `PutAsync` says so, the record keeps being found through its earlier version, and putting it again — or `ReconcileAsync` — catches up.
- **Nothing switches quietly.** When the embedding model is down a search fails as unavailable; it does not fall back to keywords or to another model.
- **Tenants are apart.** `docent.Namespace("tenant")` has its own collections and records.

Refusals are `DocentException`s with a `Kind` (invalid input, not found, conflict, unavailable), a stable `Rule` such as `unknown_attribute`, and the `Subject` the rule points at.

Keep a record to about a passage of text. An embedding model reads only so much (512 tokens for `multilingual-e5-small`); beyond that a record is found by its words only.

## The sample

`samples/Docent.Quickstart` walks through all of the above and checks each claim as it goes:

```sh
dotnet run --project samples/Docent.Quickstart -- prepare-model   # once, about 500 MB; optional
dotnet run --project samples/Docent.Quickstart -- all
dotnet run --project samples/Docent.Quickstart -- all --connection "Store=postgres; Host=localhost; …; Embedding=deterministic"
```

## Building

Building the repository itself takes the SDK version in `global.json`.

```sh
dotnet build Docent.slnx
dotnet test --solution Docent.slnx
```

The tests run the same suite on SQLite and on PostgreSQL, and need Docker for the latter.

The search engine is [FluxIndex](https://github.com/iyulab/FluxIndex): it finds candidates by meaning and by words. How texts are cut into passages, and how the two lists of candidates are put together into one, is docent's own, so what is measured for FluxIndex does not hold for docent; [bench/retrieval](bench/retrieval/README.md) measures docent itself. Local models run on [LMSupply](https://github.com/iyulab/lm-supply).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). A pull request needs its author's signature on the [contributor license agreement](CLA.md), which is one file in the pull request itself.

## License

GNU Affero General Public License v3.0 — see [LICENSE](LICENSE).
