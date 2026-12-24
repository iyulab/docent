# /// script
# requires-python = ">=3.11"
# dependencies = ["pyarrow==21.0.0"]
# ///
# -*- coding: utf-8 -*-
"""Download the sets at pinned revisions and turn them into JSON Lines. Run: uv run fetch.py"""
import hashlib, json, pathlib, urllib.request
import pyarrow.parquet as pq

DATA = pathlib.Path.cwd() / "data"
SETS = {
    "miracl-ko": ("mteb/MIRACLRetrievalHardNegatives", "d7d94fa4b946cec4a27c84653aa0cf6b33f74a3c",
                  {"corpus": "ko-corpus/dev-00000-of-00001.parquet", "queries": "ko-queries/dev-00000-of-00001.parquet", "qrels": "ko-qrels/dev-00000-of-00001.parquet"},
                  (43293, 213, 3057)),
    "autorag-ko": ("mteb/AutoRAGRetrieval", "43b817937708cb10ba519f86edb4f6885a1631a4",
                   {"corpus": "corpus/test-00000-of-00001.parquet", "queries": "queries/test-00000-of-00001.parquet", "qrels": "qrels/test-00000-of-00001.parquet"},
                   (720, 114, 114)),
    "xpqa-ko": ("mteb/XPQARetrieval", "fc4624be978945a0ceebbc4b85737258fe26330b",
                {"corpus": "kor-kor-corpus/test-00000-of-00001.parquet", "queries": "kor-kor-queries/test-00000-of-00001.parquet", "qrels": "kor-kor-qrels/test-00000-of-00001.parquet"},
                (889, 654, 1023)),
}
PINS = json.loads((pathlib.Path(__file__).parent / "pins.json").read_text())

def first(row, *names):
    return next(row[n] for n in names if n in row)

for name, (repo, revision, files, expected) in SETS.items():
    folder = DATA / name
    folder.mkdir(parents=True, exist_ok=True)
    counts = []
    for part, path in files.items():
        raw = folder / f"{part}.parquet"
        if not raw.exists():
            with urllib.request.urlopen(f"https://huggingface.co/datasets/{repo}/resolve/{revision}/{path}") as r:
                raw.write_bytes(r.read())
        digest = hashlib.sha256(raw.read_bytes()).hexdigest()
        key = f"{name}/{part}"
        if PINS[key] != digest:
            raise SystemExit(f"{key}: the bytes are not the pinned ones")
        rows = pq.read_table(raw).to_pylist()
        with open(folder / f"{part}.jsonl", "w", encoding="utf-8") as out:
            for row in rows:
                if part == "corpus":
                    row = {"id": str(first(row, "_id", "id")), "text": f"{row.get('title') or ''}\n{row['text']}" if row.get("title") else row["text"]}
                elif part == "queries":
                    row = {"id": str(first(row, "_id", "id")), "text": row["text"]}
                else:
                    row = {"query": str(first(row, "query-id", "query_id")), "doc": str(first(row, "corpus-id", "corpus_id")), "grade": int(row["score"])}
                out.write(json.dumps(row, ensure_ascii=False) + "\n")
        counts.append(len(rows))
    print(name, revision[:12], counts, "as expected" if tuple(counts) == expected else f"EXPECTED {expected}")
