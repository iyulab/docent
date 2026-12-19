# docent

Document knowledge layer for .NET: put files in, index them, and get answers back with their grounds — the source document and the location inside it.

> Status: early. Nothing is published yet.

## What it is

- **Record core** — stable record identity, a closed attribute dictionary per collection, anchors (page, offset, time) that point back into the source, and record versions. The database is the source of truth; the search engine is a way to find records, and search results are reconciled against the database.
- **Ingestion** — files to chunks, with embeddings from a local or a remote model.
- **Search engine** — [FluxIndex](https://github.com/iyulab/FluxIndex), consumed as an SDK.
- **Two deliveries from one code base** — an in-process SDK and a container image you run on your own infrastructure.

## Building

Requires the .NET SDK pinned in `global.json`.

```sh
dotnet build Docent.slnx
dotnet test Docent.slnx
```

## License

GNU Affero General Public License v3.0 — see [LICENSE](LICENSE).
