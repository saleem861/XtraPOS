"""Generate one apply file per batch from 2-apply-batch.template.sql.

Batch edges come from the last result set of 1-preview.sql (ToOrder of each batch, about 80,000 lines each).
Ranges are contiguous and open at both ends, so a line added later in the legacy DB still falls in a batch.
Usage: python make-batches.py OUTPUT_DIR
"""
import pathlib
import sys

BRANCHES = {
    "Shop1": "23b8c4d2-e2f4-f111-8b9c-00e04c1e3fc0",   # Shop1P2 (code 03)
    "Shop2": "2fc1b912-9df4-f111-81b6-b8975adfb34f",   # Shop2 (code 02)
    "swstore": "78e49b74-00f6-f111-b965-8851fb5e3ddc",  # Store (code 04)
}

# ToOrder of every batch except the last (from 1-preview.sql, 2026-12-14).
EDGES = {
    "Shop1": [130833, 479253, 664741, 816590, 1012138, 1081037, 1350425, 1473750, 1592566],
    "Shop2": [146534, 598097, 940599, 1183848, 1636687, 1769895, 1963200],
    "swstore": [],
}

MIN_INT, MAX_INT = -2147483648, 2147483647


def main(out_dir: str) -> None:
    here = pathlib.Path(__file__).resolve().parent
    template = (here / "2-apply-batch.template.sql").read_text(encoding="utf-8")
    out = pathlib.Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    for db, edges in EDGES.items():
        lows = [MIN_INT] + [e + 1 for e in edges]
        highs = edges + [MAX_INT]
        for n, (low, high) in enumerate(zip(lows, highs), start=1):
            sql = (template.replace("{DB}", db).replace("{BRANCH}", BRANCHES[db])
                   .replace("{FROM}", str(low)).replace("{TO}", str(high)))
            (out / f"ls_{db.lower()}_{n:02d}.sql").write_text(sql, encoding="utf-8")
            print(out / f"ls_{db.lower()}_{n:02d}.sql", low, high)


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "batches")
