# docent

A document knowledge layer for .NET. Put records in, and find them again together with their grounds: the text as it is stored, its version, and the place in the source it came from.

docent works like a database. You open an instance with a connection string, declare your own collections, and use it. The instance keeps its own configuration, so any other program with the connection string sees the same thing. Your code wires up no storage, no search engine and no embedding model.

> Status: early. Nothing is published yet, and the API can still change.

## Quick start

You need the .NET 10 SDK. Until packages are published, reference the source:

```sh
git clone https://github.com/iyulab/docent
dotnet new console -o hello-docent
dotnet add hello-docent reference docent/src/Docent/Docent.csproj docent/src/Docent.Embedding.Local/Docent.Embedding.Local.csproj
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

Run it again and the records are `unchanged`: the same content never raises a version.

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

## Connection strings

| Item | Meaning |
|---|---|
| `Data Source` | The folder of a SQLite instance. Created when absent. |
| `Store=postgres` | Keep the instance in PostgreSQL with [pgvector](https://github.com/pgvector/pgvector) instead. `Host`, `Port`, `Database`, `Username`, `Password` and the driver's other items apply. |
| `Schema` | PostgreSQL only: where the instance lives, `docent` by default. Its index sits beside it, in `<schema>_engine`. Several instances can share one database. |
| `Embedding` | `local`, `openai` (any server that speaks the OpenAI embeddings protocol) or `deterministic`. |
| `Model` | `local`: a `.onnx` or `.gguf` file, or a folder that holds one. `openai`: the model's name. |
| `Embedding Endpoint`, `Embedding Key`, `Dimensions` | `openai`: the server's base address, its key if it needs one, and the length of the model's vectors. |
| `Max Text Length`, `Max Batch Size`, `Max Results`, `Max Query Length` | Limits, fixed when the instance is created. |

```
Store=postgres; Host=localhost; Database=app; Username=app; Password=…; Embedding=openai; Embedding Endpoint=http://localhost:8080/v1; Model=bge-m3; Dimensions=1024
```

A missing or wrong item stops `OpenAsync` with an error that names it. Secrets stay in the connection string: they are not stored in the instance and do not appear in descriptions or errors.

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

The search engine is [FluxIndex](https://github.com/iyulab/FluxIndex); local models run on [LMSupply](https://github.com/iyulab/lm-supply).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). A pull request needs its author's signature on the [contributor license agreement](CLA.md), which is one file in the pull request itself.

## License

GNU Affero General Public License v3.0 — see [LICENSE](LICENSE).
