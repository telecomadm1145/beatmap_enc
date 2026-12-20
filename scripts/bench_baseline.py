import zipfile, re, time, random, hashlib
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
from threading import local
import zstandard as zstd
import brotli
import lzma
import lz4.frame

ZIP_PATH = r"c:\Users\ASUS\Downloads\server-074-fixed.zip"
MB = 2**20
BOM = b"\xef\xbb\xbf"

t0 = time.perf_counter()
with zipfile.ZipFile(ZIP_PATH) as z:
    items = [i for i in z.infolist() if i.filename.endswith(".osu")]
    raw_maps = [z.read(i) for i in items]
    ids = [int(Path(i.filename).stem) for i in items]

n = len(raw_maps)
raw_total = sum(len(b) for b in raw_maps)
zip_size = Path(ZIP_PATH).stat().st_size
print(f"Loaded {n} maps, raw={raw_total/MB:.3f} MiB, zip={zip_size/MB:.3f} MiB ({time.perf_counter()-t0:.2f}s)", flush=True)

modes = []
set_ids = []
for b in raw_maps:
    mm = re.search(rb"(?m)^Mode:\s*([0-3])", b[:4096])
    modes.append(int(mm[1]) if mm else 0)
    ms = re.search(rb"(?m)^BeatmapSetID:\s*(-?\d+)", b[:4096])
    set_ids.append(int(ms[1]) if ms else -1)

# LF-normalized byte-exact (+ 1-byte header flag)
lf_maps = []
for b in raw_maps:
    has_bom = 1 if b.startswith(BOM) else 0
    body = b[3:] if has_bom else b
    is_crlf = 1 if b"\r\n" in body else 0
    norm = body.replace(b"\r\n", b"\n")
    has_eol = 1 if norm.endswith(b"\n") else 0
    if has_eol: norm = norm[:-1]
    lf_maps.append(bytes([has_bom | (is_crlf << 1) | (has_eol << 2)]) + norm)
print(f"LF+1B flag total: {sum(len(x) for x in lf_maps)/MB:.3f} MiB", flush=True)

rng_order = random.Random(42).sample(range(n), 3000)

def bench_read(get_fn, rounds=2):
    vals = []
    for rep in range(rounds):
        for i in rng_order:
            s = time.perf_counter_ns()
            _ = get_fn(i)
            if rep == rounds - 1:
                vals.append(time.perf_counter_ns() - s)
    vals.sort()
    return vals[len(vals)//2]/1e3, vals[int(0.95*len(vals))]/1e3, vals[int(0.99*len(vals))]/1e3

def run_zstd(label, data_list, lvl, dic=None, groups=None, workers=8):
    th = local()
    def enc(batch):
        if not hasattr(th, "c"):
            th.c = zstd.ZstdCompressor(level=lvl, dict_data=dic, write_checksum=False)
        return [th.c.compress(x) for x in batch]
    ts = time.perf_counter()
    bs = 64 if len(data_list) > 5000 else 16
    with ThreadPoolExecutor(max_workers=workers) as pool:
        chunks = [c for res in pool.map(enc, [data_list[k:k+bs] for k in range(0, len(data_list), bs)]) for c in res]
    pack_s = time.perf_counter() - ts
    size = sum(len(c) for c in chunks) + (len(dic.as_bytes()) if dic else 0)
    dec = zstd.ZstdDecompressor(dict_data=dic)
    td = time.perf_counter()
    for c in chunks:
        _ = dec.decompress(c)
    dec_s = time.perf_counter() - td
    if groups is None:
        p50, p95, p99 = bench_read(lambda i: dec.decompress(chunks[i]))
    else:
        def get_g(i):
            k, s, e = groups[i]
            return dec.decompress(chunks[k])[s:e]
        p50, p95, p99 = bench_read(get_g)
    print(f"{label:28s} {size/MB:7.3f} MiB ({raw_total/size:5.2f}x) | pack={pack_s:5.2f}s dec={dec_s:4.2f}s | p50={p50:6.1f}us p95={p95:6.1f}us p99={p99:6.1f}us | blk={len(chunks)}", flush=True)

samples = random.Random(10).sample(raw_maps, 2000)
d_global = zstd.train_dictionary(112640, [s[:32768] for s in samples], threads=4)
d_mode = {}
for m in range(4):
    sub = [b for b, md in zip(raw_maps, modes) if md == m]
    samp = random.Random(10 + m).sample(sub, min(len(sub), 1500))
    d_mode[m] = zstd.train_dictionary(112640 if m in (0, 3) else 65536, [s[:32768] for s in samp], threads=4)

# Per-map lz4
ts = time.perf_counter()
lz4_chunks = [lz4.frame.compress(b) for b in raw_maps]
lz4_sz = sum(len(c) for c in lz4_chunks)
p50, p95, p99 = bench_read(lambda i: lz4.frame.decompress(lz4_chunks[i]))
print(f"{'raw lz4-frame':28s} {lz4_sz/MB:7.3f} MiB ({raw_total/lz4_sz:5.2f}x) | pack={time.perf_counter()-ts:5.2f}s | p50={p50:6.1f}us p95={p95:6.1f}us p99={p99:6.1f}us", flush=True)
del lz4_chunks

run_zstd("raw zstd-3", raw_maps, 3)
run_zstd("raw zstd-9", raw_maps, 9)
run_zstd("raw zstd-15", raw_maps, 15)
run_zstd("raw zstd-9+dict", raw_maps, 9, d_global)
run_zstd("raw zstd-15+dict", raw_maps, 15, d_global)
run_zstd("lf+1B zstd-15+dict", lf_maps, 15, d_global)

# Mode-specific dict (zstd-15)
ts = time.perf_counter()
th = local()
def enc_md(batch):
    if not hasattr(th, "cs"):
        th.cs = {m: zstd.ZstdCompressor(level=15, dict_data=d_mode[m]) for m in range(4)}
    return [th.cs[modes[i]].compress(raw_maps[i]) for i in batch]
with ThreadPoolExecutor(max_workers=8) as pool:
    chunks = [c for res in pool.map(enc_md, [list(range(k, min(n, k+64))) for k in range(0, n, 64)]) for c in res]
pack_s = time.perf_counter() - ts
size = sum(len(c) for c in chunks) + sum(len(d_mode[m].as_bytes()) for m in range(4))
decs = {m: zstd.ZstdDecompressor(dict_data=d_mode[m]) for m in range(4)}
td = time.perf_counter()
for i, c in enumerate(chunks): _ = decs[modes[i]].decompress(c)
dec_s = time.perf_counter() - td
p50, p95, p99 = bench_read(lambda i: decs[modes[i]].decompress(chunks[i]))
print(f"{'raw zstd-15+modedict':28s} {size/MB:7.3f} MiB ({raw_total/size:5.2f}x) | pack={pack_s:5.2f}s dec={dec_s:4.2f}s | p50={p50:6.1f}us p95={p95:6.1f}us p99={p99:6.1f}us | blk={n}", flush=True)

# Set-grouped solid blocks
for kb in (64, 256, 1024):
    order = sorted(range(n), key=lambda i: (modes[i], set_ids[i], ids[i]))
    blocks = []
    groups = [None] * n
    buf = bytearray()
    for i in order:
        if buf and len(buf) + len(raw_maps[i]) > kb * 1024:
            blocks.append(bytes(buf)); buf.clear()
        groups[i] = (len(blocks), len(buf), len(buf) + len(raw_maps[i]))
        buf += raw_maps[i]
    if buf: blocks.append(bytes(buf))
    run_zstd(f"setgrp {kb}K zstd-9", blocks, 9, None, groups)
    if kb == 256:
        run_zstd(f"setgrp {kb}K zstd-15", blocks, 15, None, groups)

# Single solid lf stream (zstd-19)
order = sorted(range(n), key=lambda i: (modes[i], set_ids[i], ids[i]))
solid = b"".join(lf_maps[i] for i in order)
ts = time.perf_counter()
c19 = zstd.ZstdCompressor(level=19, threads=8).compress(solid)
print(f"{'solid lf zstd-19':28s} {len(c19)/MB:7.3f} MiB ({raw_total/len(c19):5.2f}x) | pack={time.perf_counter()-ts:5.2f}s", flush=True)

# Brotli q5 (2k sample)
sub_idx = random.Random(7).sample(range(n), 2000)
sub_raw = sum(len(raw_maps[i]) for i in sub_idx)
ts = time.perf_counter()
br_sz = sum(len(brotli.compress(raw_maps[i], quality=5)) for i in sub_idx)
print(f"brotli-5 (2k est): {br_sz/sub_raw*raw_total/MB:7.3f} MiB (t={time.perf_counter()-ts:.2f}s/2k)", flush=True)

# LZMA-6 on 64 MiB solid sample
ts = time.perf_counter()
sl64 = solid[:64*MB]
c_lz = lzma.compress(sl64, preset=6)
c_z19_64 = zstd.ZstdCompressor(level=19, threads=8).compress(sl64)
print(f"64MiB solid sample: zstd-19={len(c_z19_64)/MB:.3f} MiB, lzma-6={len(c_lz)/MB:.3f} MiB, ratio lzma/z19={len(c_lz)/len(c_z19_64):.3f} (t={time.perf_counter()-ts:.1f}s)", flush=True)
