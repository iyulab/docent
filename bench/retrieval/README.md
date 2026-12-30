# Measuring how well docent finds

Loads a public set of Korean passages into docent, asks its questions, and scores what comes back. Loading and asking go through the public API only.

This folder holds the procedure, not results: no figures measured with it are published here yet. What is measured for [FluxIndex](https://github.com/iyulab/FluxIndex), the engine underneath, does not hold for docent, because docent puts the two lists of candidates together in a way of its own (`src/Docent/Core/Fusion.cs`).

## Run it

You need the .NET SDK of `global.json`, Python 3.11 with [uv](https://docs.astral.sh/uv/), and a local model (see «Use a real model» in the [README](../../README.md)).

```sh
cd bench/retrieval
uv run fetch.py                                                      # download the sets, each at a pinned revision
dotnet run bench.cs -- autorag-ko e5-small "Embedding=local; Model=<model folder>"
python3 score.py autorag-ko e5-small
```

`bench.cs` takes the set, a label of your choice, and a connection string without its `Data Source`. A run that was interrupted goes on where it stopped when it is started again. Everything is written below `data/` in the current folder.

A server that computes the embeddings of several requests together gives vectors that differ in their last digits, so ask it for one set at a time.

## The sets

| Name | What | Source and terms |
|---|---|---|
| `miracl-ko` | 43,293 passages of the Korean Wikipedia, 213 questions | `mteb/MIRACLRetrievalHardNegatives`, CC BY-SA 4.0 |
| `autorag-ko` | 720 pages of documents on finance, public affairs, medicine, law and commerce, 114 questions with one answer each | `mteb/AutoRAGRetrieval`, stated as MIT |
| `xpqa-ko` | 889 answers about products, 654 questions | `mteb/XPQARetrieval`, stated as CDLA-Sharing 1.0 |
| `exact-id` | `autorag-ko` with an invented identifier in each of 100 passages, asked in four ways (below) | made by `bench.cs` |
| `exact-id-2` | the same with a second draw: other passages, and identifiers of four shapes such as `E-4102` and `KT20419` | made by `bench.cs` |
| `exact-id-3` | the same with a third draw: names of letters only, such as `Kovamovos` | made by `bench.cs` |

`exact-id` has one right answer for each question, the passage that holds the identifier:

- `id`: the identifier alone.
- `idtopic`: the identifier, then the first eight words of **another** passage.
- `idq`: the identifier, then a question that **another** passage answers.
- `idask`: the identifier inside a short question that is about no passage, like «A-1234가 뜨면 어떻게 하나요» («what do I do when A-1234 appears»).

In `idtopic` and `idq` everything but the identifier leads away from the answer. They show whether an identifier holds against words that point elsewhere, which is harder than a question about the passage itself, so a low score there does not say how such a question does.

The sets are downloaded from their publishers and are not part of this repository. `pins.json` holds the SHA-256 of every file, and `fetch.py` stops when one differs.

## What the scores say

`score.py` prints nDCG@10, hit@1 and MRR@10 for docent as it is, for each leg alone (vectors, words), and for two other ways of putting the legs together, with a paired permutation test against docent as it is.

Its first line checks the measurement itself: that asking twice gives the same order, and that the order computed again from the legs' scores is the one the public API gave. When the second does not hold, `by_score(table)` no longer matches `Fusion.cs`, and the comparisons below it mean nothing. The legs are read from inside docent by reflection, since the public API has no way to turn one off.
