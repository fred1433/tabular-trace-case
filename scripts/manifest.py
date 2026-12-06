"""Writes evidence/<sha>/manifest.json: what ran, where, on which data, and what was counted.

python scripts/manifest.py <evidence folder> <dataset size>
"""
import csv
import json
import os
import pathlib
import platform
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent


def read_csv(path):
    """Rows of a CSV, with ADOMD's bracketed column names ([Table]) read as plain names (Table)."""
    with open(path, newline="", encoding="utf-8") as f:
        return [{k.strip("[]"): v for k, v in row.items()} for row in csv.DictReader(f)]


def main(argv):
    ev, size = pathlib.Path(argv[1]), argv[2]
    sources = json.loads((ROOT / "data" / "sources.json").read_text(encoding="utf-8"))
    server = os.environ.get("GITHUB_SERVER_URL", "https://github.com")
    repo = os.environ.get("GITHUB_REPOSITORY", "")
    run_id = os.environ.get("GITHUB_RUN_ID", "")
    dax_counts = {r["Table"]: int(r["Rows"]) for r in read_csv(ev / "rowcounts_dax.csv")}
    sql_counts = {r["Table"]: int(r["Rows"]) for r in read_csv(ev / "rowcounts_sql.csv")}
    params = read_csv(ev / "params.csv")[0]
    manifest = {
        "commit": os.environ.get("GITHUB_SHA", ""),
        "run_id": run_id,
        "run_attempt": os.environ.get("GITHUB_RUN_ATTEMPT", ""),
        "run_url": f"{server}/{repo}/actions/runs/{run_id}" if run_id else "",
        "repository": f"{server}/{repo}" if repo else "",
        "runner": {
            "label": "windows-2022 (GitHub-hosted)",
            "image_os": os.environ.get("ImageOS", ""),
            "image_version": os.environ.get("ImageVersion", ""),
            "processors": os.cpu_count(),
            "os": platform.platform(),
        },
        "analysis_services": json.loads((ev / "server.json").read_text(encoding="utf-8")),
        "dax_studio": {k: sources["daxstudio"][k] for k in ("version", "name", "sha256")},
        "data": {
            "source": sources["contoso"]["release"],
            "license": sources["contoso"]["license"],
            "archive": sources["contoso"]["files"][size]["name"],
            "sha256": sources["contoso"]["files"][size]["sha256"],
        },
        "rows": {t: {"engine": dax_counts.get(t), "sql_server": sql_counts.get(t), "same": dax_counts.get(t) == sql_counts.get(t)} for t in sql_counts},
        "context_parameters": params,
        "timings": "none recorded: the benchmark CSVs keep counts only (see README)",
    }
    (ev / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    bad = [t for t, v in manifest["rows"].items() if not v["same"]]
    if bad:
        sys.exit(f"row counts differ between the engine and SQL Server: {bad}")
    print("manifest written; rows:", ", ".join(f"{t} {v['engine']}" for t, v in manifest["rows"].items()))


if __name__ == "__main__":
    main(sys.argv)
