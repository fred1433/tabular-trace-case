"""Reads a VPAX file (written by DAX Studio from the engine's DMVs) and writes one CSV row per column:
table, column, cardinality, encoding, dictionary, data and hierarchy sizes in bytes, and whether the
column has an attribute hierarchy (IsAvailableInMDX). Nothing is computed outside the engine: the sizes
are the engine's, the CSV only adds them up as VertiPaq Analyzer does (data = sum of segments,
hierarchies = sum of hierarchy structures).

python scripts/vpax_columns.py <model.vpax> <columns.csv> [--describe]
"""
import csv
import json
import sys
import zipfile


def resolve(node, ids):
    if isinstance(node, dict) and "$ref" in node:
        return ids.get(node["$ref"], {})
    return node


def collect_ids(node, ids):
    if isinstance(node, dict):
        if "$id" in node:
            ids[node["$id"]] = node
        for v in node.values():
            collect_ids(v, ids)
    elif isinstance(node, list):
        for v in node:
            collect_ids(v, ids)


def name(node, ids):
    node = resolve(node, ids)
    if isinstance(node, dict):
        return node.get("Name")
    return node


def main(argv):
    if len(argv) < 3:
        sys.exit("usage: vpax_columns.py <model.vpax> <columns.csv> [--describe]")
    with zipfile.ZipFile(argv[1]) as z:
        member = next(n for n in z.namelist() if n.lower().endswith("daxmodel.json"))
        model = json.loads(z.read(member).decode("utf-8-sig"))
    ids = {}
    collect_ids(model, ids)
    if "--describe" in argv:
        t0 = model["Tables"][0]
        c0 = resolve(t0["Columns"][0], ids)
        print("model keys:", sorted(model.keys()))
        print("table keys:", sorted(t0.keys()))
        print("column keys:", sorted(c0.keys()))
        segs = c0.get("ColumnSegments") or []
        if segs:
            print("segment keys:", sorted(resolve(segs[0], ids).keys()))
    rows = []
    for table in model.get("Tables", []):
        table = resolve(table, ids)
        tname = name(table.get("TableName"), ids)
        for column in table.get("Columns", []):
            column = resolve(column, ids)
            cname = name(column.get("ColumnName"), ids)
            if column.get("ColumnType") == "RowNumber" or (cname or "").startswith("RowNumber-"):
                continue
            segments = [resolve(s, ids) for s in column.get("ColumnSegments", [])]
            hierarchies = [resolve(h, ids) for h in column.get("ColumnHierarchies", [])]
            data = column.get("DataSize", sum(s.get("UsedSize", 0) for s in segments))
            dictionary = column.get("DictionarySize", 0)
            extra = (column.get("StringIndexSize") or 0) + (column.get("FullTextIndexSize") or 0)
            if "HierarchiesSize" in column:
                hier = column["HierarchiesSize"]
            elif hierarchies:
                hier = sum(h.get("UsedSize", 0) for h in hierarchies)
            else:
                # The file keeps the engine's TotalSize (data + dictionary + hierarchies + indexes)
                # but not the hierarchy structures: the remainder is the hierarchy size.
                hier = column.get("TotalSize", 0) - dictionary - data - extra
            rows.append({
                "table": tname,
                "column": cname,
                "data_type": column.get("DataType"),
                "cardinality": column.get("ColumnCardinality"),
                "encoding": column.get("Encoding"),
                "is_available_in_mdx": bool(column.get("IsAvailableInMDX", False)),  # false is left out of the file
                "dictionary_bytes": dictionary,
                "data_bytes": data,
                "hierarchies_bytes": hier,
                "total_bytes": column.get("TotalSize", dictionary + data + hier + extra),
                "table_rows": table.get("RowsCount"),
            })
    with open(argv[2], "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0].keys()), lineterminator="\n")
        w.writeheader()
        w.writerows(rows)
    print(f"vpax {argv[1]}: {len(rows)} columns")


if __name__ == "__main__":
    main(sys.argv)
