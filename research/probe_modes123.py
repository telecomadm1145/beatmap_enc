import pickle, math, struct, time, collections
from pathlib import Path
import zstandard as zstd

MB = 2**20
SCRATCH = Path(r"C:\Users\ASUS\.gemini\antigravity\brain\ec9e03ae-2cb1-4b08-973e-4c6d3a4abfa9\scratch")
bms = pickle.loads((SCRATCH / "bms_cache.pkl").read_bytes())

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

clean = [bm for bm in bms if not is_aspire(bm)]

def enc_uvar(vals, out):
    for u in vals:
        while u >= 0x80:
            out.append((u & 0x7f) | 0x80); u >>= 7
        out.append(u)

def enc_zz1(vals):
    lo = bytearray(len(vals)); ov = []
    for i, v in enumerate(vals):
        u = (v << 1) if v >= 0 else ((-v << 1) - 1)
        if u < 255: lo[i] = u
        else: lo[i] = 255; ov.append(u - 255)
    if not ov: return b"\x00" + bytes(lo)
    ob = bytearray(); enc_uvar(ov, ob)
    return b"\x01" + bytes(lo) + bytes(ob)

c15 = zstd.ZstdCompressor(level=15)

# 1. TAIKO (mode 1): compare split (t_dk + kinds) vs joint byte (dk, type) vs 2-bit packed notes!
t_maps = [bm for bm in clean if bm["mode"] == 1]
t_split_dk, t_split_err, t_split_k = bytearray(), bytearray(), bytearray()
t_joint, t_joint_dk_ov, t_joint_err = bytearray(), [], []
t_drum_sp = bytearray()

for bm in t_maps:
    tps = [(off, bl) for off, bl, m, u, k in bm["tps"] if u]
    if not tps: continue
    ti = 0; ro, rb = tps[0]; pk = 0
    dks, errs, ks = [], [], []
    for o in bm["objs"]:
        kind, t = o[0], o[1]
        while ti + 1 < len(tps) and tps[ti+1][0] <= t + 0.01:
            ti += 1; ro, rb = tps[ti]; pk = 0
        k = round((t - ro) * 4 / rb)
        tp = int(ro + k * rb / 4)
        dk = k - pk; err = t - tp; pk = k
        dks.append(dk); errs.append(err)
        if kind == 1:
            hs = o[4]
            kat = 1 if (hs & 10) else 0
            big = 1 if (hs & 4) else 0
            kt = (kat | (big << 1))  # 0..3
            ks.append(kt)
            if 0 <= dk < 60:
                t_joint.append(kt * 60 + dk)
            else:
                t_joint.append(240 + kt)
                t_joint_dk_ov.append(dk)
        elif kind == 2:
            ks.append(4)
            t_joint.append(244)
            t_joint_dk_ov.append(dk)
            t_drum_sp += struct.pack("<d", o[9] * o[8])
        else:
            ks.append(5)
            t_joint.append(245)
            t_joint_dk_ov.append(dk)
            t_drum_sp += struct.pack("<i", o[6] - t)
    t_split_dk += enc_zz1(dks)
    t_split_err += enc_zz1(errs)
    t_split_k += bytes(ks)
    t_joint_err += errs

ts_z = len(c15.compress(bytes(t_split_dk))) + len(c15.compress(bytes(t_split_err))) + len(c15.compress(bytes(t_split_k)))
tj_ov = enc_zz1(t_joint_dk_ov)
tj_z = len(c15.compress(bytes(t_joint))) + len(c15.compress(tj_ov)) + len(c15.compress(enc_zz1(t_joint_err)))
# Even better: RLE / 2-bit-packed kinds (4 notes/byte)
print(f"TAIKO ({len(t_maps)} maps, {sum(len(m['objs']) for m in t_maps):,} objs):")
print(f"  split (dk + err + kind):       {ts_z/1024:7.1f} KiB ({ts_z/sum(len(m['objs']) for m in t_maps):.3f} B/note)")
print(f"  joint byte (kt*60+dk + err):   {tj_z/1024:7.1f} KiB ({tj_z/sum(len(m['objs']) for m in t_maps):.3f} B/note)")
print(f"  drumroll+swell extra:          {len(c15.compress(bytes(t_drum_sp)))/1024:7.1f} KiB")

# Also check taiko TP red vs green
t_tp_all = sum(len(m["tps"]) for m in t_maps)
t_tp_red = sum(sum(1 for x in m["tps"] if x[3]) for m in t_maps)
print(f"  taiko TPs: active={t_tp_all:,}, red_only={t_tp_red:,} (green SV={t_tp_all-t_tp_red:,})")

# 2. MANIA (mode 3): compare split (dk + mask) vs joint (dk, mask) for 4K and 7K!
m_maps = [bm for bm in clean if bm["mode"] == 3]
m4_maps = [bm for bm in m_maps if bm["k_keys"] == 4]
m7_maps = [bm for bm in m_maps if bm["k_keys"] == 7]

def test_mania(label, subset, use_nibble=False):
    sp_dk, sp_err, sp_mask, sp_hmask, sp_lndk, sp_lnerr = bytearray(), bytearray(), bytearray(), bytearray(), bytearray(), bytearray()
    jt_b, jt_ov, jt_err = bytearray(), [], []
    # Also test: inter-chord byte stream WITHOUT timing (just mask stream) vs WITH timing
    n_notes = 0; n_chords = 0
    for bm in subset:
        k_keys = bm["k_keys"]
        tps = [(off, bl) for off, bl, m, u, k in bm["tps"] if u]
        if not tps: continue
        ti = 0; ro, rb = tps[0]; pk = 0
        objs = bm["objs"]
        n_notes += len(objs)
        i = 0; no = len(objs)
        dks, errs, masks, hmasks, lndks, lnerrs = [], [], [], [], [], []
        while i < no:
            t = objs[i][1]
            ch = []
            while i < no and objs[i][1] == t:
                ch.append(objs[i]); i += 1
            n_chords += 1
            while ti + 1 < len(tps) and tps[ti+1][0] <= t + 0.01:
                ti += 1; ro, rb = tps[ti]; pk = 0
            k = round((t - ro) * 4 / rb)
            tp = int(ro + k * rb / 4)
            dk = k - pk; err = t - tp; pk = k
            mask = hmask = 0
            for o in ch:
                c = o[2]; mask |= (1 << c)
                if o[0] == 128:
                    hmask |= (1 << c)
                    ek = round((o[5] - ro) * 4 / rb)
                    ep = int(ro + ek * rb / 4)
                    lndks.append(ek - pk); lnerrs.append(o[5] - ep)
            dks.append(dk); errs.append(err)
            if k_keys <= 8:
                masks.append(mask); hmasks.append(hmask)
            else:
                enc_uvar([mask], masks); enc_uvar([hmask], hmasks)
            if k_keys == 4:
                # 15 non-empty masks (1..15) -> 0..14!
                # pack dk in {1, 2, 4, 3, 8, 6, 0, ...}: 15 * 16 = 240 symbols!
                if 0 <= dk < 16 and 1 <= mask <= 15:
                    jt_b.append((mask - 1) * 16 + dk)
                else:
                    jt_b.append(240 + (mask - 1) if 1 <= mask <= 15 else 255)
                    jt_ov.append(dk)
                jt_err.append(err)
            elif k_keys == 7:
                # 127 non-empty masks (1..127) -> high bit = (dk == 1)!
                if dk == 1 and 1 <= mask <= 127:
                    jt_b.append(mask)
                elif dk == 2 and 1 <= mask <= 127:
                    jt_b.append(128 + mask)
                else:
                    jt_b.append(0)
                    jt_ov.append(dk); jt_ov.append(mask)
                jt_err.append(err)
        sp_dk += enc_zz1(dks); sp_err += enc_zz1(errs); sp_mask += bytes(masks)
        if any(hmasks):
            sp_hmask += bytes(hmasks); sp_lndk += enc_zz1(lndks); sp_lnerr += enc_zz1(lnerrs)

    z_sp = sum(len(c15.compress(bytes(x))) for x in (sp_dk, sp_err, sp_mask, sp_hmask, sp_lndk, sp_lnerr) if x)
    # Also test joint WITH same hmask/ln!
    z_ln = sum(len(c15.compress(bytes(x))) for x in (sp_hmask, sp_lndk, sp_lnerr) if x)
    z_jt = (len(c15.compress(bytes(jt_b))) + len(c15.compress(enc_zz1(jt_ov))) + len(c15.compress(enc_zz1(jt_err))) + z_ln) if jt_b else 0
    print(f"MANIA {label} ({len(subset)} maps, {n_notes:,} notes, {n_chords:,} chords):")
    print(f"  split (dk+err+mask+ln):    {z_sp/1024:7.1f} KiB ({z_sp/n_notes:.3f} B/note, {z_ln/1024:.1f} KiB LN)")
    if z_jt:
        print(f"  joint (dk,mask)+err+ln:    {z_jt/1024:7.1f} KiB ({z_jt/n_notes:.3f} B/note)")
    # Check 4K nibble packed (2 masks/byte)
    if use_nibble:
        pass
    # Also check mania TPs: red vs green SV!
    tp_all = sum(len(m["tps"]) for m in subset)
    tp_red = sum(sum(1 for x in m["tps"] if x[3]) for m in subset)
    print(f"  mania TPs: active={tp_all:,}, red_only={tp_red:,} (green SV={tp_all-tp_red:,})")

test_mania("4K", m4_maps)
test_mania("7K", m7_maps)
test_mania("ALL", m_maps)

# 3. Also check MANIA: (col, dt) note-stream vs chord-bitmask for 4K/7K, and Catch juice-stream y-less pre-bake vs curve
c_maps = [bm for bm in clean if bm["mode"] == 2]
c_sl = sum(sum(1 for o in m["objs"] if o[0]==2) for m in c_maps)
c_circ = sum(sum(1 for o in m["objs"] if o[0]==1) for m in c_maps)
c_sp = sum(sum(1 for o in m["objs"] if o[0]==8) for m in c_maps)
c_sl_pts = sum(sum(len(o[7]) for o in m["objs"] if o[0]==2) for m in c_maps)
print(f"\nCATCH ({len(c_maps)} maps): fruits={c_circ:,}, juice_streams={c_sl:,} ({c_sl_pts:,} anchors, avg {c_sl_pts/max(1,c_sl):.2f}/sl), bananas={c_sp:,}")
