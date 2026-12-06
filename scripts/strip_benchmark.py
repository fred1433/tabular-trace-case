"""Keeps only the counts of a DAX Studio `dscmd benchmark` CSV and drops every timing column.

python scripts/strip_benchmark.py <raw.csv> <out.csv>

This repository publishes no duration (README, "No timings"): the raw file stays on the runner and is
deleted by the workflow. Kept columns: Sequence, Cache, StorageEngineQueryCount, VertipaqCacheMatches,
RowCount, Error. Exit 3 ("invalid collection") when the storage engine query count is zero on any run,
the documented case where dscmd falls back to a client-side clock because its server trace did not start.
"""
import csv
import sys

KEEP = ["Sequence", "Cache", "StorageEngineQueryCount", "VertipaqCacheMatches", "RowCount", "Error"]


def main(argv):
    if len(argv) != 3:
        sys.exit("usage: strip_benchmark.py <raw.csv> <out.csv>")
    with open(argv[1], newline="", encoding="utf-8-sig") as f:
        lines = list(csv.reader(f))
    start = next((i for i, row in enumerate(lines) if "Sequence" in row and "Cache" in row), None)
    if start is None:
        names = next((row for row in lines if row), [])
        print("column names of the first row:", [n for n in names if not any(ch.isdigit() for ch in n)])
        sys.exit("invalid collection: no detail header (Sequence, Cache) in the benchmark output")
    header = lines[start]
    missing = [k for k in KEEP if k not in header]
    if missing:
        print("columns found:", header)
        sys.exit(f"invalid collection: columns missing from the benchmark output: {missing}")
    rows = []
    for row in lines[start + 1:]:
        if not row or len(row) != len(header) or not row[0].strip().isdigit():
            break
        rows.append({k: row[header.index(k)].strip() for k in KEEP})
    if not rows:
        sys.exit("invalid collection: no benchmark run in the output")
    errors = [r for r in rows if r["Error"]]
    with open(argv[2], "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=KEEP, lineterminator="\n")
        w.writeheader()
        w.writerows(rows)
    if errors:
        sys.exit(f"benchmark runs reported errors: {len(errors)}")
    zero = [r["Sequence"] for r in rows if int(float(r["StorageEngineQueryCount"] or 0)) == 0]
    if zero:
        print(f"invalid collection: StorageEngineQueryCount is 0 on run(s) {', '.join(zero)} (server trace missing)")
        sys.exit(3)
    print(f"benchmark kept {len(rows)} runs, columns {', '.join(KEEP)}")


if __name__ == "__main__":
    main(sys.argv)
