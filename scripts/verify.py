"""CLI: Verify a .bme container against source .osu zip and benchmark MD5 lookup latency."""

from __future__ import annotations

import argparse
import hashlib
import random
import sys
import time
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from beatmap_enc import BeatmapArchive, is_aspire, parse_beatmap_bytes, verify_map


def main() -> None:
    ap = argparse.ArgumentParser(description="Verify .bme archive & benchmark MD5 lookup")
    ap.add_argument("bme_path", type=Path)
    ap.add_argument("--zip", type=Path, dest="zip_path", help="Optional source zip for round-trip verify")
    ap.add_argument("--bench-queries", type=int, default=3000)
    ap.add_argument("--verify-limit", type=int, default=0, help="0 = verify all maps")
    args = ap.parse_args()

    t0 = time.perf_counter()
    arch = BeatmapArchive(args.bme_path)
    print(
        f"Opened {args.bme_path} ({args.bme_path.stat().st_size/2**20:.3f} MiB) in {time.perf_counter()-t0:.3f}s | "
        f"layout={arch.layout} grp={arch.group_size} snap_1e4={arch.snap_1e4} "
        f"clean={arch.n_maps:,} aspire={arch.n_aspire:,} groups={arch.n_groups:,}"
    )

    if args.zip_path is not None:
        max_err = 0.0
        n_clean = 0
        n_asp = 0
        tv = time.perf_counter()
        with zipfile.ZipFile(args.zip_path) as z:
            infos = [i for i in z.infolist() if i.filename.endswith(".osu")]
            if args.verify_limit > 0:
                infos = infos[: args.verify_limit]
            for info in infos:
                stem = Path(info.filename).stem
                bid = int(stem) if stem.isdigit() else 0
                raw = z.read(info)
                md5 = hashlib.md5(raw).digest()
                bm = parse_beatmap_bytes(raw, bid)
                res = arch.get(md5)
                if is_aspire(bm):
                    if arch.n_aspire > 0:
                        assert res is not None and res[0] == "aspire_raw" and res[1] == raw
                        n_asp += 1
                    else:
                        assert res is None
                    continue
                assert res is not None and res[0] == "gameplay", f"Missing clean map bid={bid}"
                err = verify_map(bm, res[1], snap_1e4=arch.snap_1e4)
                if err > max_err:
                    max_err = err
                n_clean += 1
        print(
            f"Verified {n_clean:,} clean (+{n_asp:,} aspire fallback) maps in {time.perf_counter()-tv:.2f}s "
            f"(max_slider_len_err={max_err:.3e} px)"
        )

    # Benchmark random MD5 lookup + decompress + decode
    md5s = random.Random(2026).sample(arch._md5s, min(args.bench_queries, arch.n_maps))
    t_cols = []
    t_full = []
    for rep in range(2):
        for h in md5s:
            s0 = time.perf_counter_ns()
            cols = arch.get_raw_cols(h)
            s1 = time.perf_counter_ns()
            assert cols is not None
            from beatmap_enc import decode_map_cols

            _ = decode_map_cols(cols)
            s2 = time.perf_counter_ns()
            if rep == 1:
                t_cols.append(s1 - s0)
                t_full.append(s2 - s0)
    t_cols.sort()
    t_full.sort()
    n = len(t_cols)
    print(
        f"MD5 lookup bench ({n:,} queries): "
        f"cols(zdec+slice) p50={t_cols[n//2]/1e3:.1f}us p95={t_cols[int(n*0.95)]/1e3:.1f}us p99={t_cols[int(n*0.99)]/1e3:.1f}us | "
        f"full(py decode) p50={t_full[n//2]/1e3:.1f}us p95={t_full[int(n*0.95)]/1e3:.1f}us"
    )


if __name__ == "__main__":
    main()
