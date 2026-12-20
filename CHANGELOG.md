# Changelog

Changes that matter to someone who uses the packages `Docent`, `Docent.Embedding.Local` and `Docent.Files`. They share one version.

## Unreleased

## 0.1.1

- Fixed: when only a few records held a word of the query, the weakest of them scored as if it held none, and could come after a record that matched nothing. This showed in small collections and in searches narrowed by attributes. Scores of such searches change; the order of the first result does not.
- README: how many connections an instance takes in PostgreSQL, and how to open a prepared instance with a role that does not own it.

## 0.1.0

The first version.

- `Docent`: open an instance with a connection string (SQLite or PostgreSQL with pgvector), declare collections with a closed dictionary of attributes, put records with anchors, and find them again by meaning and by words together, checked against the store. Embeddings come from any server that speaks the OpenAI embeddings protocol, or from a deterministic stand-in for tests.
- `Docent.Embedding.Local`: an embedding model that runs inside your own process.
- `Docent.Files`: keep a collection in step with a folder of PDF, Word, Hangul, Markdown and plain text files, find passages in the source's own words with their place, and read around a place again. What could not be read is kept by name with its reason.
