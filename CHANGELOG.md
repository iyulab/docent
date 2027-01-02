# Changelog

Changes that matter to someone who uses the packages `Docent.Client`, `Docent`, `Docent.Embedding.Local`, `Docent.PageReading.Local`, `Docent.Reranking.Local` and `Docent.Files`, or the server. They share one version.

## Unreleased

- Server: the list of documents no longer names a file as on its way beside an empty queue, which happened when the last file was done while the list was being read. A program that waits for the queue to be empty could take the file for unfinished.
- Word files: what stands above and below every page, such as the number of the document and the date of its revision, is read and quoted once. Page numbers are left out. It used to be left out whole.
- The images of the server and of the models are made for `linux/arm64` as well as `linux/amd64`.
- A row of an Excel workbook is found by its key. When a Korean question holds a code, as in «관리번호가 본관-2인 소화기는 어디에 있나요», and no more than ten rows have a cell that is just that code, these rows come first, also after a reranker. In a sheet of like rows they used to stand behind others that differ in one digit, or not to be found at all.
- A code of Hangul and a digit, such as 본관-2, counts in a Korean question as one with a letter does. An ordinal such as 제3 does not.
- PDF files: text that does not show on its page is no longer quoted, such as white words on white paper, words covered by a box, or words of a point in size. The detail of the document says how many characters were left out. The words a scanner laid over its picture stay.
- PDF files (Unpdf 0.71.1): the last row of a table no longer comes out a second time, neither under the next table nor below its own, and tables that follow each other without text between them keep their order. Names with a short value beside them, as at the head of a report, are read line by line. A superscript stays with its word at the foot of a table. The same sentence on line after line is no longer cut in the middle. A table set sideways on an upright page is read the way it runs. A short text in the margin no longer comes out inside the sentences beside it, and a paragraph that goes on in the next column is one paragraph. A damaged file can no longer keep the reader busy without end. What remains: a name that wraps in a narrow column can have its value between its words, the last of such lines can run together with what follows, and the last row of a ruled table can, seldom, come apart when its first cell wraps.
- PowerPoint presentations and Word files (Undoc 0.41.0): the words of SmartArt diagrams are read. They used to be left out, and nothing said so. The title of a slide comes before the rest of it.
- Unhwp 0.30.1 for Hangul files: the boxed numbers of Hancom's fonts, rarer Chinese characters and emoji are no longer lost, and the words of a box in a table cell stand in that cell. LMSupply 0.149.0 for local models. Files of a folder are read again the next time it is synced.

## 0.6.0

- Scans and other pages of a PDF file that are pictures can be read. `Page Reading` in the connection string names a model: a small one inside the process (new package `Docent.PageReading.Local`), or a vision model behind an OpenAI-compatible address. Passages read from a picture say so and name the model (`Passage.ReadBy`). Pages that could not be read are named with the cause (`DocumentInfo.Pages`, reason `pictures_not_read`) and tried again on the next sync, or when the same file is put again. Without the item nothing is read from pictures, as before.
- A reranker can run inside the process: `Rerank=local` and `Rerank Model` in the connection string, with the new package `Docent.Reranking.Local`. It needs no graphics card, takes seconds for a search and about 3 GB of memory. The server has it built in, and `prepare-rerank-model` downloads the model. Without the item nothing changes.
- Excel workbooks (`.xlsx`, `.xlsm`, `.xls`) are read. A passage is one or more rows of a sheet and says which cells they are (`Passage.Sheet`, `Passage.Cells`). What stands above the columns is told beside the text and searched with it (`ColumnHeaders`, `HeaderCells`). Cells are quoted as they are shown, rounded as their format rounds them, such as `3,500` or `40.0%`. Comments are passages of their own (`Passage.Part`). Hidden sheets, rows and columns are left out, and the document says so.
- PowerPoint presentations (`.pptx`, `.pptm`, `.ppsx`, `.ppt`) are read. A passage says its slide (`Passage.Slide`), and whether it is a speaker's note (`Passage.Part`). Hidden slides are left out and named, and the detail says how much text is in hidden shapes. Slides that are pictures are read by the model of `Page Reading`, or named as not read (`DocumentPages.AreSlides`).
- `DocentRecord.SearchText`: further words by which a record is found, such as the header row of its table. They are searched and reranked with the text, before it, and are never part of the text that is returned.
- Instances get storage format 4 when this version first opens them: a few more columns and one more table. What is stored stays as it is; documents of a folder are read again when it is next synchronized, as after every version with newer readers. Versions up to 0.5.1 then refuse the instance (`instance_format_too_new`), so update every program that opens the same one. In PostgreSQL the role that opens it first must own the tables.
- Tables with merged cells keep their columns, in PDF, Word and Hangul files. The cells beside or below a merged one used to move to the left, under the wrong heading. The words of a merged cell stand once, where it begins.
- `Passage.CoveredCells` names the places in a table that are empty because a merged cell covers them, with what that cell says, so that they can be told from cells that are empty in the document. The server and its tools for agents give them as `covered_cells`. In a workbook each comes with its address.
- `Passage.MaybeContinuedCells` names the empty places at the top of a page where a table of a PDF file seems to go on from the page before, with what stands above them there. The file does not say whether they are empty or belong to that cell. The server and its tools for agents give them as `maybe_continued_cells`.
- A passage is searched with the headings above it, which are never part of the text that is quoted. In reports of the same form only the title says which month it is, and a question that names the month used to bring the first page of each report and not the list that was asked for. Documents with headings are embedded again when they are next read, which happens once when their folder is synchronized.
- A file whose text and headings stay the same while a newer reader tells its pages better gets those without being embedded again.
- Requests to an embedding server, a reranker or a model that reads pages go to the address in the connection string only. When the server there answers with another address, that is an error with its cause, and no longer followed. A key with a space or a letter beyond ASCII is refused by the name of its item.
- PDF files (Unpdf 0.69.1): in a file of a single page, a number that stands apart at the end of the first or last line, such as the total of an invoice, is no longer left out as a page number. A row of a ruled table whose cells all wrap is read as one row. Text with wide letter spacing comes out in whole words and in order. A word broken over two lines mostly comes out whole; it used to get a space in the middle. The last rows of a table without lines, when they stand alone at the top of a page, are read row by row and no longer column by column. A paragraph whose first line is indented right under its title is no longer joined to it. A page number written with dashes that stand apart from it, `- 1 -`, is left out of the text. It could stand at the start of the next page's sentence. A line that names a source under a note, and the items of a list, are paragraphs of their own more often. PDF, Word and Hangul files are read again the next time their folder is synced.
- A code with a letter and a digit inside a Korean question, as in «E-4102가 뜨면 어떻게 하나요», mostly brings the passages that hold it first when there are no more than ten of them. The other words used to outweigh it. Agents are still told to search for a number or a code alone, which is surest.
- The same holds for a name in Latin letters inside a Korean question, as in «EasyShare는 어디에 쓰는 건가요»: a word of three or more letters that no more than ten passages hold. Such a passage seldom came first.
- A question in another language than the passages finds them better. Its words match only by chance there, and what they matched used to count as much as in any question. Which language it is does not matter: the words count less when hardly any of what they found first is near in meaning.
- Agents: `search` takes the id of a document or a passage as `document` and looks only there. `find` works without an id: it looks for the exact characters in every document, or in those of one `collection`, and gives the first place in each. When nothing holds them it says so.
- The tables of an Excel workbook can be asked with a `SELECT`, to count, add up, compare and rank rows: `ListTablesAsync` and `QueryTablesAsync`, and `/tables/{name}` over HTTP. The answer says which columns and rows of the sheet it was made from (`TableAnswer.MadeFrom`).
- Agents: two more tools ask an Excel workbook as data, to count, add up, compare and rank rows. `list_tables` names its tables and columns, and `query_table` answers a `SELECT` and says which columns and rows it was made from. A query can only read the tables of the one document it names. A workbook that a program puts itself, and not from a folder, has to be put again when an earlier version read it.
- Undoc 0.40.0 for Word files, Unhwp 0.29.1 for Hangul files, LMSupply 0.148.0 for local models, FluxIndex 0.124.0 for the search index. Words that are searched for count differently, so results can come in another order. On PostgreSQL the server itself picks the best passages by their words, which is faster in large collections, and most of all in an instance made by this version. The [guide of FluxIndex](https://github.com/iyulab/FluxIndex/blob/main/docs/GUIDE.md) has the statements that give an earlier one the same keys; it is worth it from about a million passages. When an instance from an earlier version is first opened, its index of words is made again in the background, once and without the embedding model: about 20 seconds for 43,000 passages on SQLite. Searches answer meanwhile, only slower.
- Finding a collection by its name no longer counts its records. The server did so in every request, which took seconds in a collection of millions of records. The counts are read only where they are shown.
- Hangul written in separate letters, as macOS writes file names, and full-width letters and digits are found by the usual ones, and the other way round.

## 0.5.1

- Server: long files of several tenants no longer hold up the short file of another. A reader is free again as soon as a file's text is stored, and does not wait for the embedding model.
- Server: `/health` says `"store":"cannot_write"` and answers 503 when nothing can be written, as with a full disk. It used to say `ready`.
- SQLite: a full disk is also named as the reason when it keeps an instance from being opened, and when it is the search index that has no room.
- SQLite: what was deleted or replaced leaves the files of the instance and their logs within seconds while the program runs on. Its words used to stay in `index.db`, and before 0.4.1 in `records.db`, until their space was used again, and in the logs until they were written over. In a server the same goes for an uploaded file once its text is stored, also after the server was killed.
- SQLite: an instance from an earlier version is freed of the words that were left in it when it is first opened, once. That takes a few seconds for 10,000 texts and about two and a half minutes for 300,000, and as much free space as `index.db` is large. Where there is no room, or another program is writing, the instance opens all the same and the next opening tries again.
- PDF files (Unpdf 0.66.0): a page number in the outer margin no longer comes out inside the sentence beside it. A numbered heading right under another one is a heading of its own, one level down. Paragraphs that repeat the same sentence are no longer read as two columns. PDF and Word files are read again the next time their folder is synced.
- Word files (Undoc 0.38.1), FluxIndex 0.118.0.

## 0.5.0

- docent as a server: a container image that takes files and records over HTTP and gives AI agents three tools over MCP to search, read and find. Keys open one namespace each, to write or only to read. A file that was accepted survives a restart, and one tenant's load does not hold up another's. It needs no internet when it runs. The README says how to build and start it.
- `Endpoint=…; Key=…` in the connection string connects `DocentClient` to a server. The code of the program stays the same.
- New package `Docent.Client`, under the MIT license: the public types, and all that a program needs which only talks to a server. `Docent` depends on it, so programs that reference `Docent` need no change in their source. Build them again: the types moved to another assembly.
- `Rerank Endpoint` and `Rerank Model` in the connection string let a second model order the first results of a search. For passages it is given the document's name as well as the text. When it fails or is late the search answers in the order it had, and the explanation says so. Without these items nothing changes.
- Results that fit a question equally well come in the order of their IDs. Their order used to depend on when they were stored.
- `Embedding=local` names the file when a part of the model's folder is missing (`embedding_model_incomplete`). `LocalModel.PrepareRuntimeAsync` prepares the runtime without a model, and `LocalModel.PrepareAsync` writes down which commit the model is from, in `docent-source.txt`.
- PDF files (Unpdf 0.65.0): a date, a signature or a unit at the right edge stays in its line. It used to come after the paragraphs that follow it.
- Known gap in PDF files: a page number that stands in the outer margin, level with the text, can come out inside the sentence beside it on some pages.
- Known gap in SQLite instances, in earlier versions as well: what was deleted is no longer found or read, but its words can stay in the files `index.db` and `index.db-wal` until their space is used again. Where they must be gone, delete the data folder and fill a new one.
- PDF files: the last two columns of a table no longer run together under one heading when one of them is mostly empty.
- PDF files: a number at the end of a line near the edge of a page, such as an amount or a telephone number, keeps its last digit, and so does a number apart from its words there, such as the total in the last row of a table. They could be taken for a page number and left out.
- A PDF file with a broken part or a broken font is no longer refused as a whole. The page that needs it is left out and named, and the others are read.
- Text in a layer of a PDF file that is turned off is no longer quoted, since who opens the file does not see it. The document is `partial`, and its detail says how much was left out.
- A page of a PDF file that holds a picture and hardly a line of letters, such as a table pasted as an image under its title, is named among those that are mostly a picture. The picture used to have to cover half the page.
- What is filled into a PDF form is read, and so are text boxes and stamps laid over a page. They used to be left out without a word. A value that the file holds but paints nowhere makes the document `partial`, and the detail says so.
- Word files: the detail of a document says how many comments of reviewers were left out. They were left out before as well, without a word.
- All pages of a PDF file that could not be read are named, however many.
- Undoc 0.38.0 for Word files. PDF, Word, Hangul, Markdown and text files are read again the next time their folder is synced.
- Hangul files: what stands above or below every page, such as the title or the number of the document, is quoted once. It was left out of HWPX files, without a word.
- Hangul files: the detail of a document says how many memos and hidden comments were left out, and a footnote in a cell of a table is no longer lost.
- Hangul files (Unhwp 0.28.0): a paragraph under a level of numbering that was passed over gets the number that Hangul shows, and so do those after it. The levels of outline headings are right, and a paragraph taken out of the outline, such as an item of a list, no longer counts as a heading.
- PDF and Hangul files are read on Linux and Windows machines with an ARM64 processor, as Word files are.
- FluxIndex 0.117.1. A program on .NET 11 that uses Entity Framework Core 11 opens an instance without naming `Microsoft.EntityFrameworkCore.Sqlite` itself. One that stays on EF Core 10 on .NET 11 moves to 11.
- SQLite: a search in a small collection no longer takes longer the more there is beside it in the same instance. An instance from an earlier version builds an index for this when it is first opened, once; about ten seconds for 300,000 texts.
- `Embedding=local` takes less memory while a long document is loaded, at the same speed. The texts go to the model a few at a time.
- Deleting a document or a record no longer waits until all of it is embedded.
- Fixed: a document that took the index longer than 20 seconds to write or to delete, such as one of thousands of passages on a busy machine, was taken over by another worker and loaded again from the start, over and over.
- Fixed: a handle of a deleted collection could still put documents into a new collection of the same name.
- A document's name may not hold `..` as a part of its path.

## 0.4.1

- Fixed: a paragraph of a PDF file in a fixed-width font, such as a command or a serial number, was left out without a word when the rest of the file was in another font.
- Fixed: a page of a PDF file whose letters are drawn as shapes was taken for a blank one. It is now named among the pages that could not be read, as is any page without words that shows something. PDF, Word, Hangul, Markdown and text files are read again the next time their folder is synced.
- Fixed: a paragraph in a table cell of a Word file was left out when it repeated the one before it, so that the values of a cell such as «3,520 0 0 0 17,542» no longer stood beside their labels (Undoc 0.33.0).
- Word files: numbers that belong to a paragraph style, such as «제1장» or «1.2», are part of the text, and a paragraph that sets its own outline level is a heading.
- Text that a Word file hides is no longer quoted, since who opens the file does not see it. The document is `partial`, and its detail says how much was left out.
- Word files are read on Linux and Windows machines with an ARM64 processor.

## 0.4.0

- Fixed: a PDF file was refused as a whole (`damaged`) when one of its compressed parts was empty or ended without its checksum, as some programs write them. Nothing is missing from such a file, and it is now read. PDF, Word, Hangul, Markdown and text files are read again the next time their folder is synced.
- PDF files (Unpdf 0.59.3): lines that begin alike are no longer read column by column, the last row of a table that runs onto the next page keeps its words together, a number in the last row of a page is no longer taken for the page number, and a table inside one of two columns stays in its place.
- An OpenAI compatible embedding server gets up to 32 texts in one request, as an array, instead of one request for each (FluxIndex 0.116.0). Loading into an instance with a remote model is faster by most of the round trips.
- Searches of a large collection in SQLite take less time: the records a search is limited to are looked up once, not once for every word.
- `SearchRequest.WhereAny`: conditions of which one value is enough, also for a `multi` attribute. `Where` keeps its meaning.
- `SearchRequest.Among` keeps a search to up to 1,000 records by ID, or documents by name. The index looks only at those, so the others cannot crowd them out.
- `PreviewFolderAsync` says what `SyncFolderAsync` would do with a folder, and changes nothing: look at `Removed` before a scheduled sync takes documents away because a part of the folder is not connected.
- A program whose packages do not fit each other, such as one that uses EF Core 11 beside docent's EF Core 10, is refused as `packages_mismatch`, with what to reference. It used to be `index_unavailable`, as if trying again could help.

## 0.3.0

- PDF files: a heading of an article that is as large as the text, such as «제7조(교육)», is known as one also when it is the last line of a page. PDF files are read again the next time their folder is synced.
- PDF files: a page that a picture covers for the most part is named, as `partial`, also when a stamp, a document number or a title is typed on it, unless the scanner laid the words it read over the picture. A page with a picture for a background is named too: whether the picture holds words cannot be told.
- `SyncFolderAsync` refuses a folder without any files when the collection holds documents from it (`folder_empty`), and changes nothing. It used to remove them all, also when a drive was only not connected. Set `FolderSyncOptions.FolderEmptied` when the files are really gone.
- Unpdf 0.59.2.
- `SearchResult` and `DocumentSearchResult` print as their results and the explanation.

## 0.2.0

- Conditions of a search: several values for an attribute that holds one value now mean «is one of them», such as `["speaker"] = new[] { "Kim", "Lee" }`; they were refused as `attribute_not_multi`. For a `multi` attribute several values still mean «has all of them». One search allows at most 32 combinations of such values (`too_many_alternatives`), and each combination is looked up by itself. Existing instances need nothing.

## 0.1.2

- PDF files: the level of a heading is its place among the headings of the whole document, so the path of headings is no longer cut short from the second page on.
- PDF files: a page with a broken part is named as unreadable and nothing of it is quoted, also in files that are locked against copying.
- PDF files: a scanned page whose only letters are its page number or a running head is named as unreadable, and so is a file that lacks a page it says it has.
- Fixed: in a PostgreSQL database where another program had tables named `vectors` and `fluxindex_vector_identity` in the schema of the `vector` extension, a new instance wrote its vectors into those tables. It now makes its own and leaves those alone. An instance made that way by 0.1.0 or 0.1.1 has no table `vectors` in its `<schema>_engine`; make it again.
- FluxIndex 0.115.0.
- PDF files: list items keep the number or sign they begin with; short headings and paragraphs are no longer taken for the cells of a table, and a table whose cells run over several lines keeps its order and the heading above it.
- Word files: the numbers Word counts by itself, equations and the symbols of symbol fonts are now in the text. Text that was moved away with tracked changes is no longer there twice.
- PDF, Word, Hangul, Markdown and text files are read again the next time their folder is synced.

## 0.1.1

- Fixed: when only a few records held a word of the query, the weakest of them scored as if it held none, and could come after a record that matched nothing. This showed in small collections and in searches narrowed by attributes. Scores of such searches change; the order of the first result does not.
- README: how many connections an instance takes in PostgreSQL, and how to open a prepared instance with a role that does not own it.

## 0.1.0

The first version.

- `Docent`: open an instance with a connection string (SQLite or PostgreSQL with pgvector), declare collections with a closed dictionary of attributes, put records with anchors, and find them again by meaning and by words together, checked against the store. Embeddings come from any server that speaks the OpenAI embeddings protocol, or from a deterministic stand-in for tests.
- `Docent.Embedding.Local`: an embedding model that runs inside your own process.
- `Docent.Files`: keep a collection in step with a folder of PDF, Word, Hangul, Markdown and plain text files, find passages in the source's own words with their place, and read around a place again. What could not be read is kept by name with its reason.
