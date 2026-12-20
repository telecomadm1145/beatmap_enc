"""CLI: Pack a .zip archive of .osu beatmaps into an MD5-indexed .bme container."""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import time
import zipfile
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from beatmap_enc import aspire_reason, parse_beatmap_bytes, write_archive


def main() -> None:
    ap = argparse.ArgumentParser(description="Pack .osu zip into MD5-indexed .bme container")
    ap.add_argument("input_zip", type=Path, help="Input zip containing *.osu files")
    ap.add_argument("output_bme", type=Path, help="Output .bme file path")
    ap.add_argument(
        "--layout",
        choices=("per_map", "group_1frame", "group_6fam", "group_pcol"),
        default="group_6fam",
    )
    ap.add_argument("--group-size", type=int, default=64)
    ap.add_argument("--snap-1e4", action="store_true", help="Snap slider lengths within 1e-4 px")
    ap.add_argument("--zstd-level", type=int, default=15)
    ap.add_argument(
        "--aspire-mode",
        choices=("reject", "fallback"),
        default="reject",
        help="Reject Aspire/abnormal maps or keep raw zstd-compressed fallback",
    )
    ap.add_argument("--workers", type=int, default=8)
    args = ap.parse_args()

    t0 = time.perf_counter()
    clean_entries = []
    aspire_fallback = []
    reject_reasons: Counter[str] = Counter()
    raw_clean = 0
    raw_aspire = 0

    with zipfile.ZipFile(args.input_zip) as z:
        infos = [i for i in z.infolist() if i.filename.endswith(".osu")]
        for info in infos:
            stem = Path(info.filename).stem
            bid = int(stem) if stem.isdigit() else 0
            raw = z.read(info)
            md5 = hashlib.md5(raw).digest()
            bm = parse_beatmap_bytes(raw, bid)
            reason = aspire_reason(bm)
            if reason is not None:
                reject_reasons[reason] += 1
                raw_aspire += len(raw)
                if args.aspire_mode == "fallback":
                    aspire_fallback.append((md5, raw))
            else:
                raw_clean += len(raw)
                clean_entries.append((md5, bm))

    t_parse = time.perf_counter() - t0
    t1 = time.perf_counter()
    stats = write_archive(
        args.output_bme,
        clean_entries,
        layout=args.layout,
        group_size=args.group_size,
        snap_1e4=args.snap_1e4,
        zstd_level=args.zstd_level,
        aspire_fallback=aspire_fallback,
        workers=args.workers,
    )
    t_pack = time.perf_counter() - t1

    MB = 2**20
    stats["raw_clean_bytes"] = raw_clean
    stats["raw_aspire_bytes"] = raw_aspire
    stats["rejected_reasons"] = dict(reject_reasons.most_common())
    stats["parse_seconds"] = round(t_parse, 3)
    stats["pack_seconds"] = round(t_pack, 3)
    stats["ratio_clean_vs_raw"] = round(raw_clean / max(1, stats["total_bytes"]), 3)
    print(json.dumps(stats, indent=2, ensure_ascii=False))
    print(
        f"\nPacked {stats['n_maps']:,} clean maps "
        f"({raw_clean/MB:.2f} MiB raw -> {stats['total_bytes']/MB:.3f} MiB, "
        f"{stats['ratio_clean_vs_raw']:.2f}x) in {t_pack:.2f}s (parse {t_parse:.2f}s); "
        f"rejected={sum(reject_reasons.values())} ({args.aspire_mode})"
    )


if __name__ == "__main__":
    main()
