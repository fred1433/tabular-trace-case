"""Downloads a pinned file (data/sources.json) unless a copy with the right SHA-256 is already there.

python scripts/fetch.py contoso 10M <folder>
python scripts/fetch.py daxstudio - <folder>
Prints the local path. Fails if the digest differs.
"""
import hashlib
import json
import pathlib
import sys
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parent.parent


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main(argv):
    if len(argv) != 4:
        sys.exit("usage: fetch.py contoso|daxstudio <size or -> <folder>")
    kind, size, folder = argv[1], argv[2], pathlib.Path(argv[3])
    sources = json.loads((ROOT / "data" / "sources.json").read_text(encoding="utf-8"))
    if kind not in sources:
        sys.exit(f"unknown source {kind}")
    entry = sources[kind] if kind == "daxstudio" else sources[kind]["files"].get(size)
    if entry is None:
        sys.exit(f"unknown size {size}")
    folder.mkdir(parents=True, exist_ok=True)
    target = folder / entry["name"]
    if not (target.exists() and sha256(target) == entry["sha256"]):
        urllib.request.urlretrieve(entry["url"], target)
        got = sha256(target)
        if got != entry["sha256"]:
            sys.exit(f"sha256 mismatch for {entry['name']}: {got}")
    print(target)


if __name__ == "__main__":
    main(sys.argv)
