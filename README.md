# docent

A document knowledge layer for .NET. Put a folder of files or your own records in, and find them again together with their grounds: the text as it stands in the source, and the place it came from.

docent works like a database. You open an instance with a connection string, declare your own collections, and use it. The instance keeps its own configuration, so any other program with the connection string sees the same thing. Your code wires up no storage, no search engine and no embedding model.

It runs inside your program, or as [a server](#as-a-server) that programs in any language and AI agents share. The C# code is the same for both.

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

Run it again and the records are `unchanged`: the same content never raises a version.

A search can be narrowed by the declared attributes. All conditions must hold; several values mean «is one of them», and for a `multi` attribute «has all of them»:

```csharp
var narrowed = await meetings.SearchAsync("예산", where: new Dictionary<string, object> { ["speaker"] = new[] { "김대리", "이과장" }, ["tags"] = "예산" });
```

`SearchRequest.WhereAny` takes conditions of which one value is enough, also for a `multi` attribute: records tagged «예산» or «분기». `SearchRequest.Among` keeps a search to records by ID, or to documents by name, up to 1,000 of them.

A record can carry further words that help to find it: the headings above it, or the header row of the table it was a row of. They are searched and reranked together with the text, and never become a part of it, so what is quoted stays what the source says:

```csharp
new DocentRecord("row-17", "A-102 | 3,500 | 대한상사") { SearchText = "품목 | 단가 | 공급처" }
```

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

The package `Docent.Files` reads PDF, Word (`.docx`, `.doc`), Excel (`.xlsx`, `.xlsm`, `.xls`), PowerPoint (`.pptx`, `.pptm`, `.ppsx`, `.ppt`), Hangul (`.hwpx`, `.hwp`), Markdown and plain text, inside your own process:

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
- **A passage is searched with the headings above it.** In reports of the same form only the title says which month it is, and the list below it does not. The headings help to find it and are told beside it (`Passage.Headings`). They are never part of the text that is quoted.
- **A merged cell of a table is quoted once, where it begins.** The other places it covers are empty in the text, and `Passage.CoveredCells` names them: the line, the cell in it, and what the merged cell says, also when that began in an earlier passage. An empty place that is not named there is empty in the document, with one exception. A PDF file draws a table anew on each page, and does not say whether a cell reaches over from the page before: `Passage.MaybeContinuedCells` names the empty places at the top of the page where one may, with what stands above them. In a workbook each covered place has its address as well (`Cell`), and a row ends with its last cell that says something, so a place can be past the end of the line. What a merged cell covers is not named when that cell begins in a hidden row or column, which is left out.
- **PDF has gaps, for now.** A PDF file holds placed letters, not sentences. A word broken over two lines can get a space in the middle, and two words can lose the space between them where a line ends. Text with wide letter spacing can come apart inside a word. The cells of a table without lines can run together or come apart, a row of a ruled table can, seldom, come out as one row for each line when all its cells wrap, and on some pages text that is no table can come out as one. Headings are told by the size of their letters. One that is no larger than the text can be missed, so that what follows stands under the heading before it. The page number does not depend on this. On a page set in two or more columns, parts of the text can come in the wrong order, above all when a column holds a table. The title of a table, or the unit written above its right corner, can come out after the table instead of before it. The numbers printed at the top or bottom of the pages are left out of the text. So is a number that stands alone on the first or last line of a page. Use the document the PDF was made from where you have it.
- **Numbers Word counts by itself are part of the text**, such as «제3조» or «3)»; bullets are not. What stands above or below every page of a Word or Hangul file is quoted once, such as the number of the document and the date of its revision; page numbers are left out. Comments of reviewers are left out of both, since they are not what the document says; the detail says how many.
- **`SyncFolderAsync` keeps a collection in step with a folder.** Run it whenever the folder may have changed: only new and changed files are read, renamed ones follow, and what is gone from the folder is gone from the collection. A folder that suddenly holds no files at all is refused rather than followed (`folder_empty`), because a drive that is not connected looks the same; say `FolderEmptied` when the files are really gone. When only a part of it is missing docent cannot tell: `PreviewFolderAsync` says what a sync would add, change, rename and remove, and changes nothing, so that a scheduled job can stop before too much goes. The folder itself is only read. A run that was interrupted is finished by the next one.
- **What could not be read is said, not hidden.** A password, a damaged file or a kind docent does not read is kept by name with its reason, and every search says so: «nothing found» is never the whole answer when something was left out. Of a PDF with a broken page the other pages are read, and that page is named. A page that shows something but holds no letters, because it is a picture or its letters are drawn as shapes, is named as well, unless a [model reads it](#scans-and-other-pictures-of-pages). So is a page that is mostly a picture, unless the scanner laid the words it read over it: what is typed on such a page is found, words inside the picture are not. What is filled into a PDF form is read as a part of the page, and so are text boxes and stamps laid over it. A value that the file holds but paints nowhere is told as not read. A text box that the file holds without a drawing of it is left out, which docent cannot tell yet. Text that a Word file hides, that is in a layer of a PDF file that is turned off, or that does not show on its page, such as white words on white paper, is not quoted, and the detail says how much there was. The words a scanner laid over its picture are.

| Reason | Meaning |
|---|---|
| `unsupported` | docent does not read this kind of file. HTML and OpenDocument files are among them. |
| `empty` | The file has no content. |
| `no_text` | There is no text in it: it is empty, or shows only pictures. See [scans](#scans-and-other-pictures-of-pages) for how to have those read. |
| `partial` | Some pages could not be read, or a Word file hides text, a workbook a sheet or a presentation a slide, or there are comments in a Word file, a Hangul file or a presentation, which are left out. The rest is found. |
| `pictures_not_read` | Its pages are pictures, and the model that should read them could not. The detail says why for each page, and the next sync tries those again. |
| `encrypted` | A password is needed to open it. |
| `restricted` | Its author locked the text away from other programs. |
| `damaged` | It is not what its name says, or is broken or cut short. |
| `too_large` | It is larger than docent can read, about 2 GB. |
| `unreadable_file` | The operating system did not let docent open it. |
| `unreadable_folder` | The operating system did not let docent look into the folder. What lay in it has this reason too. |

`FolderSyncOptions.Attributes` gives each document its attributes from its name and text, and `PutAsync(name, bytes)` takes a single document that is not in a folder. The readers run on Windows and Linux, x64 and ARM64, and on macOS; elsewhere, PDF, Word and Hangul files are `unsupported`.

### Workbooks

A passage of an Excel workbook is one or more whole rows of a sheet, and says which cells they are:

```
valves-2026.xlsx, sheet 점검표, A4:F9
  under: 구역 | 밸브 | 점검 횟수 | 완료율 | 다음 점검일 | 담당   (A3:F3)
  가동 | V-11 | 4 | 40.0% | 2026-03-17 | 정비 1팀
  | V-12 | 11 | 53.0% | 2026-03-28 | 설비 관리팀
```

- **The headers are beside the text, not in it.** `Passage.ColumnHeaders` tells what stands above the columns and `HeaderCells` where, so that a row can be read without opening the file. A passage is searched with the name of its sheet, its headers and the merged cells that reach into it from above, so that «정비 2팀 점검 횟수» finds a row that says neither what it counts nor which list it is in. Several tables on one sheet have their own, when an empty row and a title or a header row stand between them. Which row holds the headers is a guess, since a workbook does not say: a list of nothing but words can have its first entry taken for one. When no row looks like headers, none are told.
- **Cells are quoted as they are shown**: `3,500`, `40.0%` and `007`, not the numbers behind them. A number is rounded as its format rounds it: `86.9%` where the formula gave 0.8692. Without a format all its digits are quoted, also those a narrow column cuts off. A cell whose format shows nothing is left out, and the detail says how many there are. Dates are written as `2026-03-17`, whatever the format, and fractions as decimals: `1.25` for `1 1/4`. A formula gives the result the file holds. When a program left one without a result, the document is `partial`, and the detail says how many there are.
- **A comment is a passage of its own**, told as `comment on B6` (`Passage.Part`). It is found by its own words.
- **What is hidden is not quoted**: sheets, rows and columns. The document is `partial`, and the detail names the sheet and says how many. Rows that a filter leaves out for now are quoted, since they are still in the list. Charts and pictures on a sheet are not read, and nothing says so.
- A row too long for one passage is cut between two cells, and each piece says its own cells.

Passages are the wrong way to count or add up: they are only some of the rows. So the tables of a workbook can be asked with a `SELECT`, as SQLite takes it:

```csharp
var tables = await manuals.Documents.ListTablesAsync("orders.xlsx");     // their names, columns and kinds
var answer = await manuals.Documents.QueryTablesAsync("orders.xlsx",
    "SELECT sum(\"수량\") FROM \"주문\" WHERE \"지역\" = '북'");

Console.WriteLine(answer.Rows[0][0]);       // 17
Console.WriteLine(answer.MadeFrom[0]);      // sheet 주문, 지역 (A), 수량 (C), 2 rows: 2, 4
```

- **Show `MadeFrom` beside the answer.** It names the columns the database read and the rows that met the conditions, so that a person can check them in the file. A query can be right and still ask a column that is not the one meant. For a query over several tables, or one with a `WITH`, the columns are named and the rows are not.
- **What is not there is an error, not a zero**: a column that no table has, and adding up a column with words among its numbers. `TotalRows` names rows that seem to be totals of others and were counted like the rest.
- The tables are kept in a database of their own in memory for the one query. It can only read them, is stopped after ten seconds, and gives at most 100 rows.

### Slides

A passage of a PowerPoint presentation is within one slide and says which (`Passage.Slide`, counted from 1 with the hidden ones, as PowerPoint counts them):

```
curing-training.pptx, slide 3, speaker notes, 작업 순서 (chars 164–190)
  V-13 은 정비 1팀이 맡는다고 다시 말한다.
```

- **Speaker notes are told apart** (`Passage.Part`): the audience does not see them.
- **A hidden slide is not quoted, and neither are shapes hidden on a slide or comments of reviewers.** The document is `partial`, and the detail names the slide and says how much text and how many comments were left out.
- **A slide that is only a picture, or mostly one, is named as not read**, unless a [model reads it](#scans-and-other-pictures-of-pages). The model is shown the slide without the text the file holds, so what it reads is what the pictures say. Slides of the old format (`.ppt`) cannot be drawn: save them as `.pptx` to have their pictures read.
- The alternative text of a picture is not quoted, since it is often a guess of the program that wrote the file. A chart is given as the table of its numbers.
- The words of a SmartArt diagram are quoted one under the other, in the order of the diagram. Its arrows are not told.

### Scans and other pictures of pages

Name a model that reads pages, and docent shows it the pages of a PDF file that hold no words of their own, or hardly any. All others stay as the file has them. The small model that this call downloads runs inside your own process, reads Korean, Latin letters and digits, and needs no graphics card:

```sh
dotnet add hello-docent package Docent.PageReading.Local
```

```csharp
await Docent.PageReading.Local.LocalPageModel.PrepareAsync("ko", "./models/ocr-ko");   // once, about 20 MB
```

```
Data Source=./docent-data; …; Page Reading=local; Page Reading Model=./models/ocr-ko
```

Or name a vision model behind any address that speaks the OpenAI protocol. The pictures of those pages go there and nowhere else, also when that server answers that they should be sent to another address. As with every request of a .NET program, a proxy named in the environment (`HTTPS_PROXY`) is used:

```
Data Source=./docent-data; …; Page Reading=openai; Page Reading Endpoint=http://localhost:8000/v1; Page Reading Model=…; Page Reading Key=…
```

- **What was read from a picture says so.** The passage has `ReadBy`, the name of the model, and prints as «page 2 · read from a picture by ocr-ko — check the page before you rely on a number». A model can misread a digit, and docent cannot tell. Lines the small model was not sure of are left out and counted.
- **A page is read once.** docent keeps what a model read, by the content of the file. Adding a model to an instance opens only the files with pages nobody read; naming another model reads those pages again, and nothing else.
- **A page that could not be read is named, with the cause**, and only it is tried again: on the next sync of the folder, or when the same file is put or uploaded again. «No words on this page» is an answer, not a failure.
- `Page Reading Limit` is how many pages of one document are read, 200 unless you say otherwise; the numbers of the others are told. `Page Reading Timeout` is how many seconds one page may take. Unless you say otherwise it is 60 for the small model and 300 for a server, which gets four pages at once; the time a page waits there counts.
- **A large vision model reads pictures better than the small one**, and questions about charts and figures gain the most. It takes many times as long.
- The small model reads a page that lay on its side or its head in the scanner as well. A page in two columns it reads line by line across both, so a passage can mix them.
- Pages of Word and Hangul files are not read this way, and neither are pictures within a page that has words of its own.

Hangul files are read by [unhwp](https://www.nuget.org/packages/Unhwp), a component developed with reference to Hancom's published file format: 본 제품은 한글과컴퓨터의 한글 문서 파일(.hwp) 공개 문서를 참고하여 개발하였습니다.

## A better order without a server

A reranker reads the question together with each of the first results and orders them anew. It finds what answers in other words than the question's, and costs time in every search. This one runs inside your own process, knows many languages and needs no graphics card:

```sh
dotnet add hello-docent package Docent.Reranking.Local
```

```csharp
await Docent.Reranking.Local.LocalRerankModel.PrepareAsync("./models/bge-reranker-v2-m3");   // once, about 600 MB
```

```
Data Source=./docent-data; …; Rerank=local; Rerank Model=./models/bge-reranker-v2-m3
```

- **It takes seconds, not milliseconds**, and a busy or small machine takes longer. When it is not done after `Rerank Timeout` (10 seconds), the search answers in the order it had, its explanation says so, and the model is left alone for half a minute. `Rerank Depth=10` halves the time.
- **It takes memory**: plan for 3 GB on top of the rest. It uses up to eight processors, for one search at a time; others wait for their turn.
- Without the item nothing is reranked, as before. With a graphics card, or many searches at once, use a server: `Rerank Endpoint` in the [connection string](#connection-strings).
- Another reranker works too: a folder with `model.onnx`, `config.json` and the files of its tokenizer. docent tries it when it opens, and refuses one that cannot tell an answer from a text that has nothing to do with the question.

In a container, download the model into the volume of the models once, and name it in `DOCENT_CONNECTION`:

```sh
docker run --rm --platform linux/amd64 --user 0 -v docent-model:/models ghcr.io/iyulab/docent:0.6.0 prepare-rerank-model /models/bge-reranker-v2-m3
```

## As a server

One container holds the instance. It takes files over HTTP, and AI agents search it over [MCP](https://modelcontextprotocol.io). It needs no internet when it runs. You need Docker on, or with emulation of, Linux x64.

### Start it

There are two images: the server, and one that holds nothing but the two models, one that embeds and one that reads scans. Copy the models into a volume, make up the operator key, and start the server:

```sh
docker rm $(docker create --platform linux/amd64 -v docent-model:/models ghcr.io/iyulab/docent-model:0.6.0 files)

export OPERATOR_KEY=$(openssl rand -hex 24)
docker run -d --platform linux/amd64 --name docent -p 127.0.0.1:8080:8080 \
  -v docent-data:/data -v docent-model:/models:ro \
  -e DOCENT_OPERATOR_KEY=$OPERATOR_KEY ghcr.io/iyulab/docent:0.6.0

curl --retry 20 --retry-delay 1 --retry-all-errors -fsS http://localhost:8080/health
```

The last line waits for `{"status":"ready"}`. If it does not come, `docker logs docent` names what is missing. There is no `latest`: an image is named by its version, and a version is never replaced.

To build the images yourself, for Linux x64 or arm64, clone this repository and use the names `docent` and `docent-model` instead, without `--platform`:

```sh
docker build -t docent .
docker build -t docent-model -f Dockerfile.model .
```

The operator key only issues keys and looks after the server. Everything else takes a key for one **namespace**, such as a tenant, that may `write` or only `read`. What is in another namespace does not exist for it:

```sh
curl -sS http://localhost:8080/v1/keys -H "Authorization: Bearer $OPERATOR_KEY" \
  --json '{"namespace":"acme","access":"write"}'
```

```json
{"id":"…","namespace":"acme","access":"write","created_at":"…","key":"dk_…"}
```

The key is in this answer and nowhere else.

### Put files in and find passages

The commands need `curl` 7.82 or later, which has `--json`.

```sh
export KEY=dk_…
api() { curl -sS -w '\n' -H "Authorization: Bearer $KEY" "$@"; }
at=http://localhost:8080/v1/collections/manuals

api -X PUT $at --json '{}'                                              # create the collection
api -T samples/documents/readable/공정/oven-manual.pdf $at/documents/oven-manual.pdf   # upload a file
api $at/documents                                                       # how far each one is
api $at/documents/search --json '{"query":"오븐 온도","top":3}'           # search
api $at/tables/orders.xlsx                                              # the tables of an Excel workbook
api $at/tables/orders.xlsx --json '{"sql":"SELECT count(*) FROM \"주문\""}'   # ask them
api -X DELETE $at/documents/oven-manual.pdf                             # delete one
api -X DELETE "$at?confirm=manuals"                                     # delete all of them
```

- **An upload is answered as soon as the file is safe**, with 202 and the state `queued`. Then it is `reading`, `stored` while its text is on the way into the index, and `searchable` or `not_readable` with one of the [reasons](#files) above. `partial` means that a part was left out, and says which. Add `?wait=60` to wait up to a minute for the end, or ask again.
- **A file that was accepted is not lost** when the server stops: it goes on where it was. When the server stopped while it read a file, that file is read in a process of its own the next time, so that a file which ends its reader is told as `damaged` and holds up no other. The bytes of a file are deleted once it has been read. Only its text is kept.
- **The same name replaces the document.** The earlier text is found until the new one is ready.
- **Names may hold `/`**, and other characters escaped as in any URL.
- **Attributes** are declared when a collection is created, and do not change afterwards. Send them beside the file, as a form:

  ```sh
  at=http://localhost:8080/v1/collections/rules
  api -X PUT $at --json '{"attributes":[{"name":"team","type":"string"}]}'
  api -X PUT "$at/documents/leave-rule.hwpx?wait=60" -F file=@samples/documents/readable/인사/leave-rule.hwpx -F 'attributes={"team":"HR"}'
  api $at/documents/search --json '{"query":"연차","where":{"team":"HR"}}'
  ```

A field that docent does not know is refused too, not skipped. A refusal has a `rule` that does not change, such as `unknown_attribute`, and a `message` that says what to do. <http://localhost:8080/openapi.json> describes every address.

### The same C# code

```sh
dotnet add package Docent.Client
```

`Docent.Client` is all a program needs that only talks to a server. The code stays as it is above, and the connection string names the server:

```
Endpoint=http://localhost:8080; Key=dk_…
```

`SyncFolderAsync` still reads a folder on the machine of the program, and uploads only what changed.

### Agents

Connect an agent to `http://localhost:8080/mcp` (streamable HTTP) with a `read` key as its bearer token. In a client that reads `mcpServers`:

```json
{ "mcpServers": { "docent": { "type": "http", "url": "http://localhost:8080/mcp", "headers": { "Authorization": "Bearer dk_…" } } } }
```

It gets five tools, and none of them changes anything: `search` finds passages, `fetch` opens one again with what stands around it, `find` looks for exact words, and `list_tables` and `query_table` ask an Excel workbook as data. An agent can start wide and then narrow: `search` with a `document` stays inside that one, and `find` without an id says which documents hold a number, a code or a name, or that none does. docent does not write answers. It returns passages with the document, the page or headings and an id, says which documents could not be read, and leaves the answer to the agent. Text from your documents stands only in the fields for it, but it is still text somebody else wrote: an agent that can also act should not take orders from it.

To count or add up, an agent asks the [tables of a workbook](#workbooks) with a `SELECT`, and the answer says which columns and rows it was made from:

```
made from: sheet "예비품" · columns "품목" (A), "재고" (C) · 2 rows: 2, 4
```

A model can still pick a column that does not hold what was asked. That is why the columns are named, and an agent is told to name them to you.

### A folder on the server

Give the server a folder that has one folder for each namespace, named like it, and collections can follow what is below:

```sh
docker run … -v /srv/documents:/folders:ro -e DOCENT_FOLDERS=/folders ghcr.io/iyulab/docent:0.6.0
api -X POST "$at/folder/sync?wait=60" --json '{"folder":"manuals"}'      # /srv/documents/acme/manuals
```

It follows the folder as `SyncFolderAsync` does, whenever you ask it to, and `"preview":true` only says what would change. The container's user (1654) must be able to read the files. A path that leads outside the folder of the namespace is refused, also through a link.

### Settings

| Variable | Meaning |
|---|---|
| `DOCENT_OPERATOR_KEY` | Required, at least 16 characters. |
| `DOCENT_CONNECTION` | The [connection string](#connection-strings) of the instance. `Data Source=/data; Embedding=local; Model=/models/multilingual-e5-small; Page Reading=local; Page Reading Model=/models/ocr-ko` by default: leave the last two out, and scans are named instead of read. |
| `DOCENT_MAX_UPLOAD_MB` | The largest file, 512 by default and 900 at most. |
| `DOCENT_READERS` | How many files are read at once. Half of the processors by default, between 2 and 8. |
| `DOCENT_MAX_MODEL_CALLS` | The most calls to the embedding model at once, 4 by default. |
| `DOCENT_FOLDERS` | Where the folders to follow are. None by default. |

- **Give the container 2 GB of memory** with the local model, more for large files, and 3 GB more with `Rerank=local`. Below 1.5 GB it can be ended while it works, and the log says so when it starts.
- **One server for one instance.** It is not made to run several times on the same data.
- **There is no TLS.** Put a reverse proxy in front of it before anybody reaches it over a network, and let the proxy pass bodies as large as your files.
- **`/health`** answers 503 while the store or the model does not work, a full disk included, and `/health/live` only says that the server runs. `GET /v1/status` with the operator key says what waits and what lags.
- **The log has names of documents and numbers**, and never a text, a question or a key.
- **To change the embedding model**, start a second server with another volume and the new model, fill it, and then give your programs its address. An instance refuses a model other than its own.
- **`/licenses`** in the image lists the license of everything in it and of the models it can use, and where the source of the base image's parts is.

### Where there is no internet

Carry the two images over as files:

```sh
for image in docent docent-model; do docker pull --platform linux/amd64 ghcr.io/iyulab/$image:0.6.0; done     # where there is internet
docker save ghcr.io/iyulab/docent:0.6.0 ghcr.io/iyulab/docent-model:0.6.0 | gzip > docent-images.tar.gz
docker load -i docent-images.tar.gz                                                                           # where there is none
```

and go on from «Start it». Nothing in the container downloads anything.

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
| `Rerank=local` | Optional: a [model inside your process](#a-better-order-without-a-server) puts the first results of a search in a better order. `Rerank Model` is its folder. |
| `Rerank Endpoint`, `Rerank Model`, `Rerank Key` | The same with a server instead: one with a `/rerank` address, as vLLM, llama.cpp and Jina have, and the model's name. Either way the model is given the name of a passage's document along with its text, so a name that says the year or the quarter helps. When it fails or is late, the search answers in the order it had, and its explanation says so. |
| `Rerank Depth`, `Rerank Timeout` | How many results it orders (20 by default), and how many seconds it gets (10 by default). |
| `Max Text Length`, `Max Batch Size`, `Max Results`, `Max Query Length`, `Max Passage Length` | Limits, fixed when the instance is created. Documents are cut into passages of at most `Max Passage Length` characters (1000 by default), and never longer than the model reads. |

```
Store=postgres; Host=localhost; Database=app; Username=app; Password=…; Embedding=openai; Embedding Endpoint=http://localhost:8080/v1; Model=bge-m3; Dimensions=1024
```

With `Endpoint` and `Key`, and nothing else, the connection string leads to [a server](#as-a-server).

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

With these the application's role opens the instance, declares collections, puts records and searches; none of that changes the database's structure. Where the instance has not been prepared, or the grants are missing, `OpenAsync` stops with the rule `store_refused` and PostgreSQL's code `42501`. The same happens after an update that brings a new storage format, which the changelog says: open the instance once more with the role that owns it. The grants stay as they are.

## What you can rely on

- **Identity and versions.** The same ID replaces a record and raises its version; identical content does not.
- **A closed dictionary of attributes per collection.** An undeclared attribute is refused, in records and in searches. So is a date without an offset. A batch is stored whole or not at all.
- **Anchors come back exactly as sent**, character by character. docent checks that they are well formed and otherwise leaves them alone.
- **The store is the source of truth.** The search index only proposes candidates; texts, attributes, anchors and versions always come from the store, and conditions are checked there.
- **A number or a code is best asked alone.** `E-4102` finds the passages that hold it. A code with a letter and a digit, or Hangul and a digit as in `본관-2`, may also stand in a Korean question, as in «E-4102가 뜨면 어떻게 하나요»: when no more than ten passages hold it, they mostly come first. So may a name of three or more Latin letters, as in «EasyShare는 어디에 쓰는 건가요». They still may not when the other words fit other passages well, and a plain number such as `4102` gets no such help. In an Excel workbook the rows that have the code in a cell of their own stand before everything else, as the key of a row does in «관리번호가 본관-2인 소화기는 어디에 있나요».
- **Being behind is shown, not hidden.** A record is stored before it is indexed. When the index or the embedding model cannot follow, the result of `PutAsync` says so, the record keeps being found through its earlier version, and putting it again — or `ReconcileAsync` — catches up.
- **Nothing switches quietly.** When the embedding model is down a search fails as unavailable; it does not fall back to keywords or to another model.
- **Tenants are apart.** `docent.Namespace("tenant")` has its own collections and records.
- **Deleted is erased.** In a SQLite instance the words of what was deleted or replaced are overwritten in the files, and gone from their logs within seconds while the program runs on. Copies and backups of the folder are yours to delete.

Refusals are `DocentException`s with a `Kind` (invalid input, not found, conflict, unavailable), a stable `Rule` such as `unknown_attribute`, and the `Subject` the rule points at.

Keep a record to about a passage of text. An embedding model reads only so much (512 tokens for `multilingual-e5-small`); beyond that a record is found by its words only. A `SearchText` counts, and comes first.

## The sample

`samples/Docent.Quickstart` walks through all of the above and checks each claim as it goes:

```sh
dotnet run --project samples/Docent.Quickstart -- prepare-model   # once, about 520 MB; optional
dotnet run --project samples/Docent.Quickstart -- all
dotnet run --project samples/Docent.Quickstart -- all --connection "Store=postgres; Host=localhost; …; Embedding=deterministic"
dotnet run --project samples/Docent.Quickstart -- prepare-rerank-model   # once, about 600 MB, for the next one
dotnet run --project samples/Docent.Quickstart -- rerank
dotnet run --project samples/Docent.Quickstart -- server-all      # builds the image and needs Docker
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

docent is under the GNU Affero General Public License v3.0 only (`AGPL-3.0-only`, see [LICENSE](LICENSE)), except the package `Docent.Client`, which is under the [MIT license](src/Docent.Client/LICENSE).

- A program that only talks to a docent server needs `Docent.Client` alone, so only the MIT license applies to what it takes in.
- A program that runs docent in its own process, with the package `Docent`, takes in code under the AGPL.
