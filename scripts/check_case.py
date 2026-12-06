"""Equivalence of results and performance gate, on the files of one evidence folder.

python scripts/check_case.py <evidence folder>

Reads results/<context>/<variant>.csv (DAX) for every query of queries/contexts/, results/<context>/expected.csv (SQL Server, independent of DAX),
trace/<variant>/summary.json and gate/rules.json. Writes checks/equivalence.json and checks/gate.json.
Exit 0 when the gate decides as gate/rules.json expects (the original and the rejected variant refused,
the rewritten one accepted), 1 otherwise.
"""
import csv
import json
import pathlib
import re
import sys
from decimal import Decimal

ROOT = pathlib.Path(__file__).resolve().parent.parent
VARIANTS = {
    "original": "Promo Sales (original)",
    "rewritten": "Promo Sales (rewritten)",
    "rejected": "Promo Sales (rejected)",
}


def short(column):
    """'Date'[Year] -> Year, [Value] -> Value, Year Total -> Year Total."""
    m = re.search(r"\[([^\]]+)\]\s*$", column)
    return m.group(1) if m else column.strip()


def truthy(v):
    return str(v).strip().lower() in ("true", "1")


def load(path):
    with open(path, newline="", encoding="utf-8") as f:
        reader = csv.reader(f)
        header = [short(h) for h in next(reader)]
        out = {}
        for row in reader:
            if not row:  # a lone empty cell (BLANK) written as an empty line
                row = [""] * len(header)
            r = dict(zip(header, row))
            if "Year" in r:
                year = "*" if truthy(r.get("Year Total")) else r["Year"]
                country = "*" if truthy(r.get("Country Total")) else r["Country"]
                key = f"{year}|{country}"
            else:
                key = "value"
            if key in out:
                raise ValueError(f"{path}: duplicate key {key}")
            out[key] = None if r["Value"] == "" else Decimal(r["Value"])
    return out


def compare(got, expected, tolerance):
    mismatches = []
    for key in sorted(set(got) | set(expected)):
        a, b = got.get(key, "missing"), expected.get(key, "missing")
        same = (a is None and b is None) or (
            isinstance(a, Decimal) and isinstance(b, Decimal) and abs(a - b) <= tolerance)
        if not same:
            mismatches.append({"key": key, "got": str(a), "expected": str(b)})
    return mismatches


def main(argv):
    if len(argv) != 2:
        sys.exit("usage: check_case.py <evidence folder>")
    ev = pathlib.Path(argv[1])
    rules = json.loads((ROOT / "gate" / "rules.json").read_text(encoding="utf-8"))
    tolerance = Decimal(rules["equivalence"]["absolute_tolerance"])
    # The contexts are the queries of queries/contexts/, not the folders found: a missing one is a mismatch.
    contexts = sorted(p.stem for p in (ROOT / "queries" / "contexts").glob("*.dax"))

    equivalence = {"tolerance": str(tolerance), "contexts": {}}
    for ctx in contexts:
        if not all((ev / "results" / ctx / f"{v}.csv").is_file() for v in ("expected", *VARIANTS)):
            equivalence["contexts"][ctx] = {"missing": True, "variants": {
                v: {"equal_to_sql": False, "mismatches_vs_sql": None} for v in VARIANTS}}
            continue
        expected = load(ev / "results" / ctx / "expected.csv")
        original = load(ev / "results" / ctx / "original.csv")
        entry = {"rows_expected": len(expected), "blank_expected": sum(v is None for v in expected.values()), "variants": {}}
        for variant in VARIANTS:
            got = load(ev / "results" / ctx / f"{variant}.csv")
            vs_sql = compare(got, expected, tolerance)
            vs_original = compare(got, original, tolerance)
            entry["variants"][variant] = {
                "rows": len(got),
                "equal_to_sql": not vs_sql,
                "equal_to_original": not vs_original,
                "mismatches_vs_sql": len(vs_sql),
                "first_mismatches_vs_sql": vs_sql[:5],
            }
        equivalence["contexts"][ctx] = entry

    gate = {"rules": rules["rules"], "variants": {}}
    ok = True
    for variant, measure in VARIANTS.items():
        summary = json.loads((ev / "trace" / variant / "summary.json").read_text(encoding="utf-8"))
        checks = {
            "trace_collection_valid": bool(summary["collection_valid"]),
            "no_callback": summary["se_queries_with_callback"] == 0,
            "max_se_queries": summary["se_queries"] <= rules["rules"]["max_se_queries"],
            "max_rows_materialized": summary["se_rows_materialized"] <= rules["rules"]["max_rows_materialized"],
            "same_results": all(equivalence["contexts"][c]["variants"][variant]["equal_to_sql"] for c in contexts),
        }
        failed = [k for k, v in checks.items() if not v]
        decision = "accepted" if not failed else "refused"
        expected_decision = rules["expected"][measure]
        ok &= decision == expected_decision and checks["trace_collection_valid"]
        gate["variants"][variant] = {
            "measure": measure,
            "se_queries": summary["se_queries"],
            "se_queries_with_callback": summary["se_queries_with_callback"],
            "se_rows_materialized": summary["se_rows_materialized"],
            "checks": checks,
            "failed": failed,
            "decision": decision,
            "expected_decision": expected_decision,
        }
    gate["as_expected"] = ok

    (ev / "checks").mkdir(exist_ok=True)
    (ev / "checks" / "equivalence.json").write_text(json.dumps(equivalence, indent=2) + "\n", encoding="utf-8")
    (ev / "checks" / "gate.json").write_text(json.dumps(gate, indent=2) + "\n", encoding="utf-8")
    for variant, g in gate["variants"].items():
        print(f"gate {variant}: {g['decision']} (expected {g['expected_decision']}); failed: {', '.join(g['failed']) or 'none'}")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main(sys.argv)
