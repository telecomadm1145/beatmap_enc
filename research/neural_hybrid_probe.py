import pickle, math, time, random
from pathlib import Path
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

SCRATCH = Path(r"C:\Users\ASUS\.gemini\antigravity\brain\ec9e03ae-2cb1-4b08-973e-4c6d3a4abfa9\scratch")
MB = 2**20
device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

def is_aspire(bm):
    for off, bl, meter, uninh, kiai in bm["tps"]:
        if not math.isfinite(off) or not math.isfinite(bl): return True
        if meter <= 0 or meter > 64: return True
        if uninh and (bl < 1.0 or bl > 60000.0): return True
        if not uninh and (bl >= 0 or bl < -10000.0 or bl > -1.0): return True
    for v in (bm["hp"], bm["cs"], bm["od"], bm["ar"], bm["sm"], bm["st"], bm["stack_len"]):
        if not math.isfinite(v): return True
    if bm["sm"] <= 0 or bm["sm"] > 20: return True
    for o in bm["objs"]:
        kind, t = o[0], o[1]
        if t < -10000 or t > 86400000: return True
        if bm["mode"] == 3 and kind not in (1, 128): return True
        if bm["mode"] in (0, 2) and kind in (1, 2):
            if o[2] < -512 or o[2] > 1024 or o[3] < -512 or o[3] > 896: return True
        if kind == 2:
            if len(o[7]) > 2000 or o[8] <= 0 or o[8] > 500: return True
            if not math.isfinite(o[9]) or o[9] < 0 or o[9] > 1e6: return True
            if o[6] not in (b"L", b"P", b"B", b"C"): return True
            for px, py in o[7]:
                if px < -2048 or px > 2560 or py < -2048 or py > 2432: return True
        elif kind == 8 and (o[6] < t or o[6] - t > 600000): return True
        elif kind == 128 and (o[5] < t or o[5] - t > 600000): return True
    return False

print("Loading cached beatmaps...", flush=True)
t0 = time.perf_counter()
bms = pickle.loads((SCRATCH / "bms_cache.pkl").read_bytes())
clean = [bm for bm in bms if not is_aspire(bm)]
std_maps = [bm for bm in clean if bm["mode"] == 0 and len(bm["objs"]) >= 32]
# Count exact clean std objects & exact clean non-red slider anchors for apples-to-apples MiB math!
tot_std_objs = sum(len(bm["objs"]) for bm in clean if bm["mode"] == 0)
tot_nonred_anchors = 0
for bm in clean:
    if bm["mode"] != 0: continue
    for o in bm["objs"]:
        if o[0] != 2: continue
        ct, pts = o[6], o[7]
        ax, ay = o[2], o[3]
        is_b = (ct == b"B")
        for nx, ny in pts:
            if is_b and nx == ax and ny == ay:
                continue
            tot_nonred_anchors += 1
            ax, ay = nx, ny

z15_xy_mib = 21.054
z15_an_mib = 13.905
z15_xy_b = z15_xy_mib * MB * 8 / tot_std_objs
z15_an_b = z15_an_mib * MB * 8 / tot_nonred_anchors
print(f"Clean std objs={tot_std_objs:,} (codec_v2 z15={z15_xy_mib:.3f} MiB = {z15_xy_b:.3f} b/obj)", flush=True)
print(f"Clean std non-red anchors={tot_nonred_anchors:,} (codec_v2 z15={z15_an_mib:.3f} MiB = {z15_an_b:.3f} b/anchor)", flush=True)

# Beatmapset-grouped split (zero song leakage!)
set_ids = sorted({bm["set_id"] for bm in std_maps})
random.Random(123).shuffle(set_ids)
val_sets = set(set_ids[:len(set_ids)//10])
train_maps = [bm for bm in std_maps if bm["set_id"] not in val_sets]
val_maps = [bm for bm in std_maps if bm["set_id"] in val_sets]

# ---------------- PROBE A: UPGRADED std (x, y) WITH FUTURE dt/kind + SLIDER_END + D4-FLIP AUG ----------------
SEQ = 128
def build_xy_data(maps):
    xs, ys, dts, ndts, ks, nks, css, pex, pey = [], [], [], [], [], [], [], [], []
    for bm in maps:
        objs = bm["objs"]
        n = len(objs)
        xa = np.empty(n, np.int16); ya = np.empty(n, np.int16)
        da = np.empty(n, np.float32); ka = np.empty(n, np.int8)
        ea = np.empty(n, np.int16); fa = np.empty(n, np.int16)  # prev object approx end (last anchor if slider!)
        pt = objs[0][1]
        for i, o in enumerate(objs):
            k = o[0]; t = o[1]
            x, y = (o[2], o[3]) if k in (1, 2) else (256, 192)
            xa[i] = min(512, max(0, x)); ya[i] = min(384, max(0, y))
            da[i] = max(0.0, min(2000.0, float(t - pt))); pt = t
            ka[i] = 0 if k == 1 else (1 if k == 2 else 2)
            if k == 2 and o[7]:
                if o[8] % 2 == 1:
                    ex, ey = o[7][-1]
                else:
                    ex, ey = x, y
                ea[i] = min(512, max(0, ex)); fa[i] = min(384, max(0, ey))
            else:
                ea[i] = xa[i]; fa[i] = ya[i]
        nda = np.empty(n, np.float32); nda[:-1] = da[1:]; nda[-1] = 0.0
        nka = np.empty(n, np.int8); nka[:-1] = ka[1:]; nka[-1] = 0
        for s in range(0, n - SEQ, SEQ):
            xs.append(xa[s:s+SEQ]); ys.append(ya[s:s+SEQ])
            dts.append(da[s:s+SEQ]); ndts.append(nda[s:s+SEQ])
            ks.append(ka[s:s+SEQ]); nks.append(nka[s:s+SEQ])
            pex.append(ea[s:s+SEQ]); pey.append(fa[s:s+SEQ])
            css.append(bm["cs"])
    return (np.stack(xs), np.stack(ys), np.stack(dts), np.stack(ndts),
            np.stack(ks), np.stack(nks), np.stack(pex), np.stack(pey), np.array(css, np.float32))

print("\nBuilding Probe A (std x,y + future dt/kind + prev_slider_end)...", flush=True)
trA = build_xy_data(train_maps)
vaA = build_xy_data(val_maps)
print(f"trA={trA[0].shape} vaA={vaA[0].shape}", flush=True)

# 4-way flip augmentation (X->512-X, Y->384-Y) preserves EXACT playfield bounds [0,512]x[0,384]!
def aug_flip(bx, by, bpex, bpey):
    B = bx.shape[0]
    fx = torch.randint(0, 2, (B, 1), device=bx.device).bool()
    fy = torch.randint(0, 2, (B, 1), device=bx.device).bool()
    bx = torch.where(fx, 512 - bx, bx)
    bpex = torch.where(fx, 512 - bpex, bpex)
    by = torch.where(fy, 384 - by, by)
    bpey = torch.where(fy, 384 - bpey, bpey)
    return bx, by, bpex, bpey

class HybridGRUxy(nn.Module):
    def __init__(self, d=192, layers=2):
        super().__init__()
        self.ex = nn.Embedding(514, 24)
        self.ey = nn.Embedding(386, 24)
        # Rich decoder-known context: prev x,y, prev_end, dx, dy, log_dt, log_next_dt, kind, next_kind, cs
        self.gru = nn.GRU(48 + 14, d, num_layers=layers, batch_first=True)
        self.hx = nn.Linear(d, 513)
        self.ex_c = nn.Embedding(513, 24)
        self.hy = nn.Sequential(nn.Linear(d + 24, d), nn.GELU(), nn.Linear(d, 385))

    def forward(self, X, Y, DT, NDT, K, NK, PEX, PEY, CS):
        B, T = X.shape
        px = torch.cat([torch.full((B, 1), 513, device=X.device, dtype=torch.long), X[:, :-1]], 1)
        py = torch.cat([torch.full((B, 1), 385, device=X.device, dtype=torch.long), Y[:, :-1]], 1)
        pe_x = torch.cat([torch.full((B, 1), 256, device=X.device, dtype=torch.long), PEX[:, :-1]], 1)
        pe_y = torch.cat([torch.full((B, 1), 192, device=X.device, dtype=torch.long), PEY[:, :-1]], 1)
        xn = px.float() / 256.0 - 1.0; yn = py.float() / 192.0 - 1.0
        enx = pe_x.float() / 256.0 - 1.0; eny = pe_y.float() / 192.0 - 1.0
        dx = torch.zeros_like(xn); dx[:, 1:] = xn[:, 1:] - xn[:, :-1]
        dy = torch.zeros_like(yn); dy[:, 1:] = yn[:, 1:] - yn[:, :-1]
        cont = torch.stack([
            torch.log1p(DT) / 6.0, torch.log1p(NDT) / 6.0,
            (K == 1).float(), (K == 2).float(),
            (NK == 1).float(), (NK == 2).float(),
            (CS.unsqueeze(1).expand(B, T) - 4.0) / 3.0,
            xn, yn, enx, eny, dx, dy,
            (px % 4).float() / 4.0,
        ], -1)
        h, _ = self.gru(torch.cat([self.ex(px), self.ey(py), cont], -1))
        lx = self.hx(h)
        ly = self.hy(torch.cat([h, self.ex_c(X)], -1))
        return lx, ly

def run_probe_a(name, model, epochs=8, bs=256, lr=2.5e-3):
    model = model.to(device)
    np_tot = sum(p.numel() for p in model.parameters())
    opt = torch.optim.AdamW(model.parameters(), lr=lr, weight_decay=1e-4)
    N = trA[0].shape[0]
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=epochs * ((N + bs - 1) // bs))
    v = [torch.from_numpy(a).to(device) for a in vaA]
    vX, vY, vDT, vNDT, vK, vNK, vPE, vPF, vCS = v[0].long(), v[1].long(), v[2], v[3], v[4].long(), v[5].long(), v[6].long(), v[7].long(), v[8]
    t0 = time.perf_counter()
    best = 999.0
    for ep in range(1, epochs + 1):
        model.train()
        perm = np.random.default_rng(10 + ep).permutation(N)
        for s in range(0, N, bs):
            idx = perm[s:s+bs]
            bx = torch.from_numpy(trA[0][idx]).long().to(device)
            by = torch.from_numpy(trA[1][idx]).long().to(device)
            bdt = torch.from_numpy(trA[2][idx]).to(device)
            bndt = torch.from_numpy(trA[3][idx]).to(device)
            bk = torch.from_numpy(trA[4][idx]).long().to(device)
            bnk = torch.from_numpy(trA[5][idx]).long().to(device)
            bpe = torch.from_numpy(trA[6][idx]).long().to(device)
            bpf = torch.from_numpy(trA[7][idx]).long().to(device)
            bcs = torch.from_numpy(trA[8][idx]).to(device)
            bx, by, bpe, bpf = aug_flip(bx, by, bpe, bpf)
            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                lx, ly = model(bx, by, bdt, bndt, bk, bnk, bpe, bpf, bcs)
                loss = F.cross_entropy(lx[:, 8:].reshape(-1, 513), bx[:, 8:].reshape(-1)) + \
                       F.cross_entropy(ly[:, 8:].reshape(-1, 385), by[:, 8:].reshape(-1))
            loss.backward(); torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0); opt.step(); sched.step()
        model.eval()
        tbx = tby = tn = 0.0
        with torch.no_grad(), torch.amp.autocast("cuda", dtype=torch.bfloat16):
            for s in range(0, len(vX), 256):
                lx, ly = model(vX[s:s+256], vY[s:s+256], vDT[s:s+256], vNDT[s:s+256], vK[s:s+256], vNK[s:s+256], vPE[s:s+256], vPF[s:s+256], vCS[s:s+256])
                tbx += F.cross_entropy(lx[:, 8:].reshape(-1, 513), vX[s:s+256, 8:].reshape(-1), reduction="sum").item()
                tby += F.cross_entropy(ly[:, 8:].reshape(-1, 385), vY[s:s+256, 8:].reshape(-1), reduction="sum").item()
                tn += vX[s:s+256, 8:].numel()
        b = (tbx + tby) / tn / math.log(2)
        best = min(best, b)
        if ep in (1, 2, 4, 6, 8):
            print(f"  [{name}] ep {ep}/{epochs} val={b:.3f} b/obj (t={time.perf_counter()-t0:.1f}s)", flush=True)
    # Estimate compressed size (int8 weights ≈ 0.85 bytes/param after zstd, or 1.0B/param raw)
    w_mib = np_tot / MB
    gross_mib = tot_std_objs * (z15_xy_b - best) / 8 / MB
    print(f"==> {name}: params={np_tot:,} (int8={w_mib:.2f} MiB) | best={best:.3f} b/obj | vs z15({z15_xy_b:.3f}b): gross -{gross_mib:.2f} MiB, net {w_mib - gross_mib:+.2f} MiB", flush=True)
    return model, best, w_mib

xy_model, xy_b, xy_w = run_probe_a("HybridGRU(d192,L2)+aug+ctx", HybridGRUxy(d=192, layers=2), epochs=8)

# ---------------- REAL BIT-EXACT RANGE CODER TEST ON 10 VAL MAPS (verify neural->compressor!) ----------------
# Simple 32-bit integer Range Coder (exact CDF sum = 4096, every symbol freq >= 1)
def logits_to_cdf(logits_1d, total=4096):
    probs = torch.softmax(logits_1d.float(), dim=-1).cpu().numpy()
    K = len(probs)
    # Reserve 1 per symbol, distribute remainder proportionally
    rem = total - K
    freqs = np.maximum(1, 1 + np.floor(probs * rem).astype(np.int64))
    diff = int(total - freqs.sum())
    if diff > 0:
        freqs[np.argmax(probs)] += diff
    elif diff < 0:
        order = np.argsort(-freqs)
        for j in order:
            take = min(-diff, int(freqs[j] - 1))
            freqs[j] -= take; diff += take
            if diff == 0: break
    cdf = np.zeros(K + 1, dtype=np.int64)
    np.cumsum(freqs, out=cdf[1:])
    return freqs, cdf

# Arithmetic / range coder (classic Martin/Schindler 64-bit interval)
def ac_encode(symbols_cdfs):
    # symbols_cdfs: list of (sym, cum_low, freq, total)
    low = 0
    high = (1 << 32) - 1
    out = bytearray()
    pending = 0
    HALF = 1 << 31
    QTR = 1 << 30
    THREE_QTR = 3 << 30
    for sym, cl, fr, tot in symbols_cdfs:
        rng = high - low + 1
        high = low + (rng * (cl + fr)) // tot - 1
        low = low + (rng * cl) // tot
        while True:
            if high < HALF:
                out.append(0)
                for _ in range(pending): out.append(1)
                pending = 0
                low <<= 1; high = (high << 1) | 1
            elif low >= HALF:
                out.append(1)
                for _ in range(pending): out.append(0)
                pending = 0
                low = (low - HALF) << 1; high = ((high - HALF) << 1) | 1
            elif low >= QTR and high < THREE_QTR:
                pending += 1
                low = (low - QTR) << 1; high = ((high - QTR) << 1) | 1
            else:
                break
    pending += 1
    if low < QTR:
        out.append(0)
        for _ in range(pending): out.append(1)
    else:
        out.append(1)
        for _ in range(pending): out.append(0)
    # pack bits into bytes
    nb = len(out)
    b = bytearray((nb + 7) >> 3)
    for i, bit in enumerate(out):
        if bit: b[i >> 3] |= 1 << (i & 7)
    return bytes(b), nb

def ac_decode(data_bytes, n_steps, get_cdf):
    nb = len(data_bytes) * 8
    def bit(pos):
        if pos >= nb: return 0
        return (data_bytes[pos >> 3] >> (pos & 7)) & 1
    low = 0; high = (1 << 32) - 1
    code = 0; bp = 0
    for _ in range(32):
        code = (code << 1) | bit(bp); bp += 1
    HALF = 1 << 31; QTR = 1 << 30; THREE_QTR = 3 << 30
    out = []
    for step in range(n_steps):
        freqs, cdf = get_cdf(step, out)
        tot = int(cdf[-1])
        rng = high - low + 1
        val = ((code - low + 1) * tot - 1) // rng
        # binary search cdf
        sym = int(np.searchsorted(cdf, val, side="right")) - 1
        cl = int(cdf[sym]); fr = int(freqs[sym])
        high = low + (rng * (cl + fr)) // tot - 1
        low = low + (rng * cl) // tot
        while True:
            if high < HALF:
                low <<= 1; high = (high << 1) | 1; code = (code << 1) | bit(bp); bp += 1
            elif low >= HALF:
                low = (low - HALF) << 1; high = ((high - HALF) << 1) | 1; code = ((code - HALF) << 1) | bit(bp); bp += 1
            elif low >= QTR and high < THREE_QTR:
                low = (low - QTR) << 1; high = ((high - QTR) << 1) | 1; code = ((code - QTR) << 1) | bit(bp); bp += 1
            else:
                break
        out.append(sym)
    return out

# Verify bit-exact AC round-trip on 2 val chunks (256 objects!) using CPU float32 deterministic model!
print("\nVerifying REAL arithmetic coding round-trip (quantized CDF=4096) on CPU...", flush=True)
xy_cpu = xy_model.to("cpu").eval()
torch.set_num_threads(1)
# Encode 1 sequence of 128 objects (256 symbols: x_0, y_0, x_1, y_1, ...)
sX = torch.from_numpy(vaA[0][0:1]).long()
sY = torch.from_numpy(vaA[1][0:1]).long()
sDT = torch.from_numpy(vaA[2][0:1]); sNDT = torch.from_numpy(vaA[3][0:1])
sK = torch.from_numpy(vaA[4][0:1]).long(); sNK = torch.from_numpy(vaA[5][0:1]).long()
sPE = torch.from_numpy(vaA[6][0:1]).long(); sPF = torch.from_numpy(vaA[7][0:1]).long()
sCS = torch.from_numpy(vaA[8][0:1])
with torch.no_grad():
    lx, ly = xy_cpu(sX, sY, sDT, sNDT, sK, sNK, sPE, sPF, sCS)
    pairs = []
    for t in range(128):
        fx, cx = logits_to_cdf(lx[0, t], 4096)
        sx = int(sX[0, t])
        pairs.append((sx, int(cx[sx]), int(fx[sx]), 4096))
        fy, cy = logits_to_cdf(ly[0, t], 4096)
        sy = int(sY[0, t])
        pairs.append((sy, int(cy[sy]), int(fy[sy]), 4096))
ac_bytes, ac_bits = ac_encode(pairs)
# Decode step-by-step using ONLY previously decoded symbols!
# (Use same logits from pre-computed sequential check? No, actually run GRU step-by-step!)
dec_cache = {}
def get_cdf_fn(step, prev):
    t = step // 2
    if step % 2 == 0:
        # Build prefix tensors up to t
        cur_x = torch.zeros(1, t + 1, dtype=torch.long)
        cur_y = torch.zeros(1, t + 1, dtype=torch.long)
        for j in range(t):
            cur_x[0, j] = prev[2*j]; cur_y[0, j] = prev[2*j + 1]
        with torch.no_grad():
            lxt, _ = xy_cpu(cur_x, cur_y, sDT[:, :t+1], sNDT[:, :t+1], sK[:, :t+1], sNK[:, :t+1], sPE[:, :t+1], sPF[:, :t+1], sCS)
        dec_cache["cx"] = cur_x; dec_cache["cy"] = cur_y
        return logits_to_cdf(lxt[0, t], 4096)
    else:
        cur_x = dec_cache["cx"]; cur_y = dec_cache["cy"]
        cur_x[0, t] = prev[-1]
        with torch.no_grad():
            _, lyt = xy_cpu(cur_x, cur_y, sDT[:, :t+1], sNDT[:, :t+1], sK[:, :t+1], sNK[:, :t+1], sPE[:, :t+1], sPF[:, :t+1], sCS)
        return logits_to_cdf(lyt[0, t], 4096)
ts_ac = time.perf_counter()
decoded_syms = ac_decode(ac_bytes, 256, get_cdf_fn)
truth_syms = [v for t in range(128) for v in (int(sX[0, t]), int(sY[0, t]))]
assert decoded_syms == truth_syms, "AC ROUND-TRIP MISMATCH!"
print(f"  AC BIT-EXACT ROUND-TRIP PASS! 128 objs -> {ac_bits} bits ({ac_bits/128:.2f} b/obj, {len(ac_bytes)} bytes) — verified!", flush=True)

# ---------------- PROBE B: SLIDER ANCHOR PREDICTOR ----------------
# Predict non-red anchor (dx, dy) relative to previous anchor (or start)!
# Context: curveType (0..3), slider_length, prev_dx, prev_dy, anchor_idx, total_pts, start_x, start_y
print("\nBuilding Probe B (std slider anchors, non-red, conditioned on curveType+length+prev_vec)...", flush=True)
def build_anchor_data(maps, max_anchors=1500000):
    # Arrays: dx_cls ([-256..256] -> 513), dy_cls ([-256..256] -> 513), ctx floats (10), ct_id (0..3)
    # Count OOB (|dx| > 256 or |dy| > 256)
    dxs, dys, cts, ctxs = [], [], [], []
    oob = 0; tot = 0
    for bm in maps:
        for o in bm["objs"]:
            if o[0] != 2: continue
            ct, pts, slides, length = o[6], o[7], o[8], o[9]
            ct_i = 0 if ct == b"P" else (1 if ct == b"L" else (2 if ct == b"B" else 3))
            ax, ay = o[2], o[3]
            pdx = pdy = 0
            npts = len(pts)
            is_b = (ct == b"B")
            after_red = 0
            for q, (nx, ny) in enumerate(pts):
                if is_b and nx == ax and ny == ay:
                    after_red = 1
                    continue
                tot += 1
                dx, dy = nx - ax, ny - ay
                if abs(dx) > 256 or abs(dy) > 256: oob += 1
                dxs.append(max(-256, min(256, dx)) + 256)
                dys.append(max(-256, min(256, dy)) + 256)
                cts.append(ct_i)
                ctxs.append((
                    ax / 256.0 - 1.0, ay / 192.0 - 1.0,
                    pdx / 128.0, pdy / 128.0,
                    min(500.0, length) / 200.0,
                    math.log1p(npts) / 4.0,
                    q / max(1.0, float(npts)),
                    float(after_red),
                    float(q == 0),
                    float(slides) / 4.0,
                ))
                pdx, pdy = dx, dy
                ax, ay = nx, ny
                after_red = 0
                if tot >= max_anchors: break
            if tot >= max_anchors: break
        if tot >= max_anchors: break
    return (np.array(dxs, np.int16), np.array(dys, np.int16),
            np.array(cts, np.int8), np.array(ctxs, np.float32), oob, tot)

trB = build_anchor_data(train_maps, max_anchors=2000000)
vaB = build_anchor_data(val_maps, max_anchors=400000)
print(f"trB={len(trB[0]):,} (oob={trB[4]}) vaB={len(vaB[0]):,} (oob={vaB[4]})", flush=True)

class AnchorMLP(nn.Module):
    def __init__(self, hid=256):
        super().__init__()
        self.ect = nn.Embedding(4, 8)
        self.net = nn.Sequential(
            nn.Linear(10 + 8, hid), nn.GELU(),
            nn.Linear(hid, hid), nn.GELU(),
            nn.Linear(hid, hid), nn.GELU(),
        )
        self.hx = nn.Linear(hid, 513)
        self.ex = nn.Embedding(513, 32)
        self.hy = nn.Sequential(nn.Linear(hid + 32, hid), nn.GELU(), nn.Linear(hid, 513))
    def forward(self, ct, ctx, dx):
        h = self.net(torch.cat([self.ect(ct), ctx], -1))
        lx = self.hx(h)
        ly = self.hy(torch.cat([h, self.ex(dx)], -1))
        return lx, ly

def run_probe_b(name, model, epochs=6, bs=2048, lr=3e-3):
    model = model.to(device)
    np_tot = sum(p.numel() for p in model.parameters())
    opt = torch.optim.AdamW(model.parameters(), lr=lr, weight_decay=1e-4)
    N = len(trB[0])
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=epochs * ((N + bs - 1) // bs))
    vdx = torch.from_numpy(vaB[0]).long().to(device)
    vdy = torch.from_numpy(vaB[1]).long().to(device)
    vct = torch.from_numpy(vaB[2]).long().to(device)
    vctx = torch.from_numpy(vaB[3]).to(device)
    t0 = time.perf_counter()
    best = 999.0
    for ep in range(1, epochs + 1):
        model.train()
        perm = np.random.default_rng(20 + ep).permutation(N)
        for s in range(0, N, bs):
            idx = perm[s:s+bs]
            bdx = torch.from_numpy(trB[0][idx]).long().to(device)
            bdy = torch.from_numpy(trB[1][idx]).long().to(device)
            bct = torch.from_numpy(trB[2][idx]).long().to(device)
            bctx = torch.from_numpy(trB[3][idx]).to(device)
            # Random D4 symmetry (flip X/Y + swap X/Y)!
            # Keep simple 4-way flip + X/Y swap? Flip only since ax/ay have 512 vs 384 bounds!
            fx = torch.randint(0, 2, (len(idx),), device=device).bool()
            fy = torch.randint(0, 2, (len(idx),), device=device).bool()
            bdx = torch.where(fx, 512 - bdx, bdx)
            bdy = torch.where(fy, 512 - bdy, bdy)
            bctx = bctx.clone()
            bctx[:, 0] = torch.where(fx, -bctx[:, 0], bctx[:, 0])
            bctx[:, 2] = torch.where(fx, -bctx[:, 2], bctx[:, 2])
            bctx[:, 1] = torch.where(fy, -bctx[:, 1], bctx[:, 1])
            bctx[:, 3] = torch.where(fy, -bctx[:, 3], bctx[:, 3])
            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast("cuda", dtype=torch.bfloat16):
                lx, ly = model(bct, bctx, bdx)
                loss = F.cross_entropy(lx, bdx) + F.cross_entropy(ly, bdy)
            loss.backward(); opt.step(); sched.step()
        model.eval()
        tbx = tby = 0.0
        with torch.no_grad(), torch.amp.autocast("cuda", dtype=torch.bfloat16):
            for s in range(0, len(vdx), 4096):
                lx, ly = model(vct[s:s+4096], vctx[s:s+4096], vdx[s:s+4096])
                tbx += F.cross_entropy(lx, vdx[s:s+4096], reduction="sum").item()
                tby += F.cross_entropy(ly, vdy[s:s+4096], reduction="sum").item()
        b = (tbx + tby) / len(vdx) / math.log(2)
        best = min(best, b)
        print(f"  [{name}] ep {ep}/{epochs} val={b:.3f} b/anchor (t={time.perf_counter()-t0:.1f}s)", flush=True)
    w_mib = np_tot / MB
    gross_mib = tot_nonred_anchors * (z15_an_b - best) / 8 / MB
    print(f"==> {name}: params={np_tot:,} (int8={w_mib:.2f} MiB) | best={best:.3f} b/anchor | vs z15({z15_an_b:.3f}b): gross -{gross_mib:.2f} MiB, net {w_mib - gross_mib:+.2f} MiB", flush=True)
    return best, w_mib

an_b, an_w = run_probe_b("AnchorMLP(h256)+flip", AnchorMLP(hid=256), epochs=6)

# ---------------- SUMMARY ----------------
print("\n=== HYBRID SUMMARY (19,892 clean maps, vs cold per-col zstd-15 = 49.418 MiB / snap_1e4 47.578 MiB) ===", flush=True)
xy_save = tot_std_objs * (z15_xy_b - xy_b) / 8 / MB
an_save = tot_nonred_anchors * (z15_an_b - an_b) / 8 / MB
tot_w = xy_w + an_w
print(f"  std (x,y)  gross save: -{xy_save:.2f} MiB (model int8: +{xy_w:.2f} MiB)", flush=True)
print(f"  sl_anchors gross save: -{an_save:.2f} MiB (model int8: +{an_w:.2f} MiB)", flush=True)
print(f"  TOTAL NET (15k std maps): -{xy_save+an_save-tot_w:.2f} MiB -> ~{47.58 - (xy_save+an_save-tot_w):.2f} MiB (snap_1e4) / ~{48.62 - (xy_save+an_save-tot_w):.2f} MiB (exact_f64)", flush=True)
print(f"  At 10x corpus scale (model amortized 10x): gross -{xy_save+an_save:.2f} MiB/10x-unit (~{(47.58 - xy_save - an_save):.2f} MiB per 20k maps!)", flush=True)
