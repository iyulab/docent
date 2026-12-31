# -*- coding: utf-8 -*-
"""Score the runs bench.cs wrote.  python3 -I score.py <set> <label> [<label> ...] [runs=<folder>]

Per label: the public API's order, each leg alone, and the fusions replayed from the legs' raw scores.
The replay of the fusion docent ships must give the API's own order, or the other replays mean nothing.
"""
import collections, json, math, pathlib, random, re, sys

ROOT = pathlib.Path.cwd() / "data"
FAR = 10**9
RUNS = next((a[5:] for a in sys.argv if a.startswith("runs=")), "runs")
TEXT = {}  # what the passages of the set say
DEPTH, HEAD = 400, 50  # how far docent reads each leg whatever is asked for · where its scale is pinned


def lines(path):
    with open(path, encoding="utf-8") as f:
        for line in f:
            yield line.rstrip("\n").split("\t")


def ndcg(ranked, rels, k=10):
    got = sum(rels.get(d, 0) / math.log2(i + 2) for i, d in enumerate(ranked[:k]))
    best = sum(g / math.log2(i + 2) for i, g in enumerate(sorted(rels.values(), reverse=True)[:k]))
    return got / best if best else 0.0


def mrr(ranked, rels, k=10):
    return next((1 / (i + 1) for i, d in enumerate(ranked[:k]) if rels.get(d, 0) > 0), 0.0)


def hit1(ranked, rels):
    return float(bool(ranked) and rels.get(ranked[0], 0) > 0)


def recall(ranked, rels, k=100):
    wanted = {d for d, g in rels.items() if g > 0}
    return len(wanted & set(ranked[:k])) / len(wanted)


# Worked out by hand.
assert abs(ndcg(["b", "x", "a"], {"a": 3, "b": 1, "z": 0}) - 0.688530) < 1e-5
assert mrr(["x", "a"], {"a": 1}) == 0.5 and hit1(["x", "a"], {"a": 1}) == 0 and recall(["x", "a"], {"a": 1, "b": 1}) == 0.5


def rrf(v, k, _):
    """Reciprocal ranks, ties to the one the words found: what docent shipped before, and how it settles ties now."""
    score, words = collections.defaultdict(float), {d: i for i, (d, _) in reversed(list(enumerate(k)))}
    for leg in (v, k):
        for i, (d, _) in enumerate(leg):
            score[d] += 1.0 / (60 + i + 1)
    return sorted(score, key=lambda d: (-score[d], words.get(d, FAR), d.encode("utf-16-be")))


def anchored(leg, matches_only=False):
    """1 at the leg's first score, 0 at its fiftieth, 0 beyond: no part of it depends on how far the leg was read.
    A leg that ends before its fiftieth puts 0 at its last score; the keyword leg, which holds matches only, puts it
    below that: at no match for a single candidate, nearer the last score the closer the leg came to fifty."""
    if not leg:
        return {}
    head = min(len(leg), HEAD)
    top, low = leg[0][1], leg[head - 1][1]
    if matches_only and low > 0:
        low *= (head - 1) / (HEAD - 1)
    return {d: (min(1.0, max(0.0, (s - low) / (top - low))) if top > low else float(i < HEAD)) for i, (d, s) in enumerate(leg)}


def by_score(weight):
    def fuse(v, k, query):
        a, nv, nk = weight(query, k, v), anchored(v), anchored(k, matches_only=True)
        shipped = {d: i for i, d in enumerate(rrf(v, k, query))}
        score = {d: a * nv.get(d, 0) + (1 - a) * nk.get(d, 0) for d in {**nv, **nk}}
        return sorted(score, key=lambda d: (-score[d], shipped[d]))
    return fuse


def names_few(query, k, wanted):
    """Whether a word of the wanted kind stands by itself in one to ten of the passages the words found."""
    codes = [w for w in re.findall(r"[A-Za-z0-9]+(?:[-_./]+[A-Za-z0-9]+)*", query) if wanted(w)]
    held = (re.compile(rf"(?<![A-Za-z0-9]){re.escape(c)}(?![A-Za-z0-9])", re.I | re.A) for c in codes)
    return any(0 < sum(bool(h.search(TEXT[d])) for d, _ in k) <= 10 for h in held)


def table(query, k, v):
    """The vector leg's share, as docent ships it."""
    words, korean = len(query.split()), bool(re.search("[가-힣]", query))
    if words <= 2:
        return 0.4
    share = 0.6 if korean or words > 5 else 0.5
    if names_few(query, k, lambda w: re.search("[0-9]", w) and re.search("[A-Za-z]", w)):
        return 0.4 if korean else share
    if korean and names_few(query, k, re.compile("[A-Za-z]{3,}").fullmatch):
        return 0.4
    by_chance = len(k) >= 10 and len({d for d, _ in k[:10]} & {d for d, _ in v[:HEAD]}) < 2
    return 0.8 if by_chance else share


def shown(values):
    return sum(values) / len(values)


def permutation(a, b, rounds=10000):
    """Two-sided paired sign-flip test."""
    diff, rng = [x - y for x, y in zip(a, b)], random.Random(7)
    diff = [d for d in diff if d]
    seen = abs(sum(diff)) - 1e-12
    return (1 + sum(abs(sum(d if rng.random() < .5 else -d for d in diff)) >= seen for _ in range(rounds))) / (rounds + 1)


def main(name, labels):
    with open(ROOT / name / "corpus.jsonl", encoding="utf-8") as f:
        TEXT.update((row["id"], row["text"]) for row in map(json.loads, f))
    qrels = collections.defaultdict(dict)
    with open(ROOT / name / "qrels.jsonl", encoding="utf-8") as f:
        for line in f:
            row = json.loads(line)
            qrels[row["query"]][row["doc"]] = row["grade"]
    asked = dict(lines(ROOT / RUNS / f"{name}.queries.tsv"))
    ids = [q for q in asked if any(g > 0 for g in qrels[q].values())]
    kinds = {"": ids} if not name.startswith("exact-id") else {k: [q for q in ids if q.startswith(k + "-")] for k in ("id", "idtopic", "idq", "idask")}

    for label in labels:
        api = {}
        for run in ("top10", "top10b", "top50", "top100"):
            api[run] = collections.defaultdict(list)
            if not (ROOT / RUNS / f"{name}.{label}.{run}.tsv").exists():
                continue
            for q, _, d, _ in lines(ROOT / RUNS / f"{name}.{label}.{run}.tsv"):
                api[run][q].append(d)
        legs = {"V": collections.defaultdict(list), "K": collections.defaultdict(list)}
        for q, leg, _, d, s in lines(ROOT / RUNS / f"{name}.{label}.legs.tsv"):
            legs[leg][q].append((d, float(s)))

        def replay(fuse, depth=DEPTH):
            return {q: fuse(legs["V"][q][:depth], legs["K"][q][:depth], asked[q]) for q in ids}

        print(f"\n## {name} · {label} · {len(ids)} questions")
        shipped = replay(by_score(table))
        same = sum(api["top10"][q] == api["top10b"][q] for q in ids)
        print(f"asked twice, same order: {same}/{len(ids)} · replay = API: "
              + " · ".join(f"top {t} {sum(shipped[q][:t] == api[run][q] for q in ids)}/{len(ids)}" if api[run] else f"top {t} not asked" for t, run in ((10, "top10"), (50, "top50"), (100, "top100"))))
        if api["top50"]:
            print(f"first ten unchanged between top 10 and top 50 (public API): {sum(api['top10'][q] == api['top50'][q][:10] for q in ids)}/{len(ids)}")
        systems = {
            "public API, top 10": api["top10"],
            "vector leg alone": {q: [d for d, _ in legs["V"][q]] for q in ids},
            "keyword leg alone": {q: [d for d, _ in legs["K"][q]] for q in ids},
            "by ranks": replay(rrf),
            "by score, a=0.5": replay(by_score(lambda *_: .5)),
        }
        for kind, members in kinds.items():
            base = [ndcg(systems["public API, top 10"][q], qrels[q]) for q in members]
            vector = [ndcg(systems["vector leg alone"][q], qrels[q]) for q in members]
            print(f"\n| {kind or 'system'} | nDCG@10 | hit@1 | MRR@10 | against the API: difference · p · better/worse | against the vector leg: difference · p |\n|---|---|---|---|---|---|")
            for title, order in systems.items():
                n = [ndcg(order[q], qrels[q]) for q in members]
                against = "" if title.startswith("public") else f"{shown(n) - shown(base):+.4f} · {permutation(n, base):.4f} · {sum(x > y for x, y in zip(n, base))}/{sum(x < y for x, y in zip(n, base))}"
                over = "" if title.startswith("vector") else f"{shown(n) - shown(vector):+.4f} · {permutation(n, vector):.4f}"
                print(f"| {title} | {shown(n):.4f} | {shown([hit1(order[q], qrels[q]) for q in members]):.3f} | {shown([mrr(order[q], qrels[q]) for q in members]):.4f} | {against} | {over} |")
        wide, whose = (api["top100"], "API") if api["top100"] else (shipped, "replayed")
        print("\nthe answer among the first 100 (Recall@100): "
              f"{whose} {shown([recall(wide[q], qrels[q]) for q in ids]):.4f} · vector {shown([recall([d for d, _ in legs['V'][q]], qrels[q]) for q in ids]):.4f} · keyword {shown([recall([d for d, _ in legs['K'][q]], qrels[q]) for q in ids]):.4f}")


main(sys.argv[1], [a for a in sys.argv[2:] if not a.startswith("runs=")])
