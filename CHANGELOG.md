# Changelog

Changes that matter to someone who uses the packages `Docent`, `Docent.Embedding.Local` and `Docent.Files`. They share one version.

## Unreleased

## 0.1.0

The first version.

- `Docent`: open an instance with a connection string (SQLite or PostgreSQL with pgvector), declare collections with a closed dictionary of attributes, put records with anchors, and find them again by meaning and by words together, checked against the store. Embeddings come from any server that speaks the OpenAI embeddings protocol, or from a deterministic stand-in for tests.
- `Docent.Embedding.Local`: an embedding model that runs inside your own process.
- `Docent.Files`: keep a collection in step with a folder of PDF, Word, Hangul, Markdown and plain text files, find passages in the source's own words with their place, and read around a place again. What could not be read is kept by name with its reason.
