"""SOAv2 gameplay-object columnar codec for osu! modes 0/1/2/3.

Key design choices:
- Red timing-point segmented 1/4-beat grid timestamps (exact 0 ms integer round-trip).
- Mode-specific decoding rules:
  - Mode 0 (std): dt-binned (stream/jump/slow) + cf_shift=2 bitplanes + Bezier red-anchor bits
                  + 2nd-order slider anchor deltas + exact_f64 or snap_1e4 (<1e-4 px) slider lengths.
  - Mode 1 (taiko): joint (kt*60 + dk) byte encoding; drops x/y and drumroll anchor curves.
  - Mode 2 (catch): drops y (LegacyConvertedY is editor-only), shifts JuiceStream anchors by -y_obj,
                    keeps format_version (<8 affects TickDistanceMultiplier).
  - Mode 3 (mania): drops y/AR/StackLeniency/SM/ST, folds x into column index,
                    packs simultaneous chords as bitmasks with beat-grid LN endTimes.
"""

from __future__ import annotations

import math
import struct
from typing import Any

from .primitives import (
    dec_svar_n,
    dec_uvar_n,
    dec_uvar_one,
    dec_zz1,
    dec_zz2,
    enc_svar,
    enc_uvar,
    enc_zz1,
    enc_zz2,
    join_cf2,
    pack_bits,
    split_cf2,
    unpack_bits,
    unpack_nibbles,
)

COL_NAMES: tuple[str, ...] = (
    "hdr",
    "tp_f",
    "tp_off_d",
    "tp_off_f",
    "tp_bl_t",
    "tp_bl_i",
    "tp_bl_f",
    "tp_m",
    "seg_n",
    "t_dk",
    "t_err",
    "kinds",
    "s_lo",
    "s_x",
    "s_y",
    "j_lo",
    "j_x",
    "j_y",
    "w_lo",
    "w_x",
    "w_y",
    "cx",
    "sl_ct",
    "sl_np",
    "sl_red",
    "sl_lo",
    "sl_ax",
    "sl_ay",
    "sl_sl",
    "sl_lt",
    "sl_lk",
    "sl_lf",
    "sp",
    "tk_j",
    "tk_ov",
    "tk_err",
    "tk_ds",
    "m_mask",
    "m_hmask",
    "m_lndk",
    "m_lnerr",
)
COL_IDX: dict[str, int] = {name: i for i, name in enumerate(COL_NAMES)}

FAMILIES_6: tuple[tuple[str, ...], ...] = (
    ("hdr", "tp_f", "tp_off_d", "tp_off_f", "tp_bl_t", "tp_bl_i", "tp_bl_f", "tp_m", "seg_n"),
    ("t_dk", "t_err", "tk_j", "tk_ov", "tk_err", "tk_ds"),
    ("kinds", "cx", "m_mask", "m_hmask", "m_lndk", "m_lnerr", "sp"),
    ("s_lo", "j_lo", "w_lo", "sl_lo"),
    ("s_x", "s_y", "j_x", "j_y", "w_x", "w_y"),
    ("sl_ct", "sl_np", "sl_red", "sl_ax", "sl_ay", "sl_sl", "sl_lt", "sl_lk", "sl_lf"),
)

_TAG_D = {3: 4, 4: 8, 5: 3, 6: 6, 7: 12, 8: 16}
_CT_MAP = (b"P", b"L", b"P", b"L", b"B", b"C")


def encode_map_cols(bm: dict[str, Any], snap_1e4: bool = False) -> dict[str, bytes]:
    """Encode a clean parsed beatmap into a dictionary of named column byte streams."""
    mode = bm["mode"]
    cols: dict[str, bytes] = {}
    hdr = bytearray()
    flags = mode & 3
    if bm["stack_len"] != 0.7:
        flags |= 4
    tps = bm["tps"]
    objs = bm["objs"]
    hdr.append(bm["ver"] & 0xFF)
    hdr.append(flags)
    hdr += struct.pack("<6f", bm["hp"], bm["cs"], bm["od"], bm["ar"], bm["sm"], bm["st"])
    if flags & 4:
        hdr += struct.pack("<f", bm["stack_len"])
    enc_uvar([len(tps), len(objs)], hdr)
    cols["hdr"] = bytes(hdr)

    # Use float32 SliderMultiplier matching the decoded header value
    sm_f32 = struct.unpack("<f", struct.pack("<f", bm["sm"]))[0]

    # TimingPoints
    tp_f = bytearray()
    tp_off_d: list[int] = []
    tp_off_f = bytearray()
    tp_bl_t = bytearray()
    tp_bl_i: list[int] = []
    tp_bl_f = bytearray()
    tp_m = bytearray()
    prev_off = 0
    for off, bl, meter, uninh, _kiai in tps:
        f = 1 if uninh else 0
        if off.is_integer():
            io = int(off)
            tp_off_d.append(io - prev_off)
            prev_off = io
        else:
            f |= 2
            tp_off_f += struct.pack("<d", off)
        if uninh and meter != 4:
            f |= 4
            tp_m.append(meter)
        tp_f.append(f)
        if bl == -100.0:
            tp_bl_t.append(0)
        elif bl.is_integer() and -1000 <= bl <= 10000:
            tp_bl_t.append(1)
            tp_bl_i.append(int(bl))
        elif not uninh and bl < 0:
            sv_pct = round((-100.0 / bl) * 100.0)
            if sv_pct > 0 and abs(bl - (-100.0 / (sv_pct / 100.0))) <= abs(bl) * 1e-11:
                tp_bl_t.append(2)
                tp_bl_i.append(sv_pct)
            else:
                tp_bl_t.append(4)
                tp_bl_f += struct.pack("<d", bl)
        elif uninh and bl > 0:
            bpm10 = round((60000.0 / bl) * 10.0)
            if bpm10 > 0 and abs(bl - (60000.0 / (bpm10 / 10.0))) <= abs(bl) * 1e-11:
                tp_bl_t.append(3)
                tp_bl_i.append(bpm10)
            else:
                tp_bl_t.append(4)
                tp_bl_f += struct.pack("<d", bl)
        else:
            tp_bl_t.append(4)
            tp_bl_f += struct.pack("<d", bl)

    cols["tp_f"] = bytes(tp_f)
    if tp_off_d:
        cols["tp_off_d"] = enc_zz1(tp_off_d)
    if tp_off_f:
        cols["tp_off_f"] = bytes(tp_off_f)
    cols["tp_bl_t"] = bytes(tp_bl_t)
    if tp_bl_i:
        b = bytearray()
        enc_svar(tp_bl_i, b)
        cols["tp_bl_i"] = bytes(b)
    if tp_bl_f:
        cols["tp_bl_f"] = bytes(tp_bl_f)
    if tp_m:
        cols["tp_m"] = bytes(tp_m)

    # Reconstruct exact encoded beatLengths so encoder & decoder see bit-identical doubles
    dec_tps = []
    bi = 0
    bf = 0
    for idx_t, (off, _bl, meter, uninh, _kiai) in enumerate(tps):
        tg = tp_bl_t[idx_t]
        if tg == 0:
            bl_d = -100.0
        elif tg == 1:
            bl_d = float(tp_bl_i[bi])
            bi += 1
        elif tg == 2:
            bl_d = -100.0 / (tp_bl_i[bi] / 100.0)
            bi += 1
        elif tg == 3:
            bl_d = 60000.0 / (tp_bl_i[bi] / 10.0)
            bi += 1
        else:
            bl_d = struct.unpack_from("<d", tp_bl_f, bf)[0]
            bf += 8
        dec_tps.append((off, bl_d, meter, uninh))
    red_tps = [(off, bl) for off, bl, _meter, uninh in dec_tps if uninh]
    if not red_tps:
        red_tps = [(0.0, 500.0)]

    def split_by_red(time_list: list[int]) -> list[int]:
        counts = [0] * len(red_tps)
        ri = 0
        nr = len(red_tps)
        for t in time_list:
            while ri + 1 < nr and red_tps[ri + 1][0] <= t + 0.01:
                ri += 1
            counts[ri] += 1
        return counts

    # --- MODE 3: MANIA ---
    if mode == 3:
        k_keys = bm["k_keys"]
        groups = []
        i = 0
        no = len(objs)
        while i < no:
            t = objs[i][1]
            ch = []
            while i < no and objs[i][1] == t:
                ch.append(objs[i])
                i += 1
            groups.append((t, ch))
        seg_n = split_by_red([g[0] for g in groups])
        t_dk: list[int] = []
        t_err: list[int] = []
        masks = bytearray()
        hmasks = bytearray()
        ln_dk: list[int] = []
        ln_err: list[int] = []
        gi = 0
        for ri, cnt in enumerate(seg_n):
            ro, rb = red_tps[ri]
            pk = 0
            for _ in range(cnt):
                t, ch = groups[gi]
                gi += 1
                k = round((t - ro) * 4.0 / rb)
                tp = int(ro + k * rb / 4.0)
                t_dk.append(k - pk)
                t_err.append(t - tp)
                pk = k
                mask = 0
                hmask = 0
                for o in sorted(ch, key=lambda z: z[2]):
                    c = o[2]
                    mask |= 1 << c
                    if o[0] == 128:
                        hmask |= 1 << c
                        ek = round((o[5] - ro) * 4.0 / rb)
                        ep = int(ro + ek * rb / 4.0)
                        ln_dk.append(ek - pk)
                        ln_err.append(o[5] - ep)
                if k_keys <= 8:
                    masks.append(mask)
                    hmasks.append(hmask)
                else:
                    enc_uvar([mask], masks)
                    enc_uvar([hmask], hmasks)
        b = bytearray()
        enc_uvar([len(groups)] + seg_n, b)
        cols["seg_n"] = bytes(b)
        cols["t_dk"] = enc_zz1(t_dk)
        if any(t_err):
            cols["t_err"] = enc_zz1(t_err)
        cols["m_mask"] = bytes(masks)
        if any(hmasks):
            cols["m_hmask"] = bytes(hmasks)
            if ln_dk:
                cols["m_lndk"] = enc_zz1(ln_dk)
            if any(ln_err):
                cols["m_lnerr"] = enc_zz1(ln_err)
        return cols

    # --- MODE 1: TAIKO ---
    if mode == 1:
        seg_n = split_by_red([o[1] for o in objs])
        tk_j = bytearray()
        tk_ov: list[int] = []
        tk_err: list[int] = []
        tk_ds = bytearray()
        oi = 0
        for ri, cnt in enumerate(seg_n):
            ro, rb = red_tps[ri]
            pk = 0
            for _ in range(cnt):
                o = objs[oi]
                oi += 1
                kind, t = o[0], o[1]
                k = round((t - ro) * 4.0 / rb)
                tp = int(ro + k * rb / 4.0)
                dk = k - pk
                pk = k
                tk_err.append(t - tp)
                if kind == 1:
                    hs = o[4]
                    kt = (1 if hs & 10 else 0) | ((1 if hs & 4 else 0) << 1)
                    if 0 <= dk < 60:
                        tk_j.append(kt * 60 + dk)
                    else:
                        tk_j.append(240 + kt)
                        tk_ov.append(dk)
                elif kind == 2:
                    tk_j.append(244)
                    tk_ov.append(dk)
                    tk_ds += struct.pack("<Bd", min(255, o[8]), o[9])
                    if o[8] >= 255:
                        enc_uvar([o[8]], tk_ds)
                else:
                    tk_j.append(245)
                    tk_ov.append(dk)
                    enc_svar([o[6] - t], tk_ds)
        b = bytearray()
        enc_uvar(seg_n, b)
        cols["seg_n"] = bytes(b)
        cols["tk_j"] = bytes(tk_j)
        if tk_ov:
            cols["tk_ov"] = enc_zz1(tk_ov)
        if any(tk_err):
            cols["tk_err"] = enc_zz1(tk_err)
        if tk_ds:
            cols["tk_ds"] = bytes(tk_ds)
        return cols

    # --- MODE 0: STD & MODE 2: CATCH ---
    seg_n = split_by_red([o[1] for o in objs])
    t_dk = []
    t_err = []
    kinds = bytearray()
    s_dx: list[int] = []
    s_dy: list[int] = []
    j_dx: list[int] = []
    j_dy: list[int] = []
    w_x: list[int] = []
    w_y: list[int] = []
    cx_dx: list[int] = []
    sl_ct = bytearray()
    sl_np: list[int] = []
    sl_red: list[int] = []
    sl_adx: list[int] = []
    sl_ady: list[int] = []
    sl_sl = bytearray()
    sl_lt = bytearray()
    sl_lk: list[int] = []
    sl_lf = bytearray()
    sp_dur: list[int] = []
    prev_len = None
    px = 0
    py = 0
    pt = 0
    gti = 0
    green_sv = 1.0
    oi = 0

    for ri, cnt in enumerate(seg_n):
        ro, rb = red_tps[ri]
        pk = 0
        for _ in range(cnt):
            o = objs[oi]
            oi += 1
            kind, t = o[0], o[1]
            while gti < len(dec_tps) and dec_tps[gti][0] <= t + 0.01:
                _off, _bl, _m, _u = dec_tps[gti]
                green_sv = 1.0 if _u else (-100.0 / min(-10.0, max(-1000.0, _bl)))
                gti += 1
            k = round((t - ro) * 4.0 / rb)
            tp = int(ro + k * rb / 4.0)
            t_dk.append(k - pk)
            t_err.append(t - tp)
            pk = k
            dt = t - pt
            pt = t
            kinds.append(0 if kind == 1 else (1 if kind == 2 else 2))

            if mode == 2:
                if kind in (1, 2):
                    cx_dx.append(o[2] - px)
                    px = o[2]
                    y_obj = o[3]
                else:
                    y_obj = 192
                x_obj = px
            else:
                if kind in (1, 2):
                    x_obj, y_obj = o[2], o[3]
                else:
                    x_obj, y_obj = 256, 192
                if dt <= 115:
                    s_dx.append(x_obj - px)
                    s_dy.append(y_obj - py)
                elif dt <= 250:
                    j_dx.append(x_obj - px)
                    j_dy.append(y_obj - py)
                else:
                    w_x.append(x_obj)
                    w_y.append(y_obj)
                if kind in (1, 2):
                    px, py = x_obj, y_obj

            if kind == 2:
                ct, pts, slides, length = o[6], o[7], o[8], o[9]
                if ct == b"P" and len(pts) == 2:
                    sl_ct.append(0)
                elif ct == b"L" and len(pts) == 1:
                    sl_ct.append(1)
                elif ct == b"P":
                    sl_ct.append(2)
                    sl_np.append(len(pts))
                elif ct == b"L":
                    sl_ct.append(3)
                    sl_np.append(len(pts))
                elif ct == b"B":
                    sl_ct.append(4)
                    sl_np.append(len(pts))
                else:
                    sl_ct.append(5)
                    sl_np.append(len(pts))

                ax, ay = x_obj, y_obj
                adx = 0
                ady = 0
                is_b = ct == b"B"
                for nx, ny in pts:
                    ndx, ndy = nx - ax, ny - ay
                    if is_b:
                        if ndx == 0 and ndy == 0:
                            sl_red.append(1)
                            continue
                        sl_red.append(0)
                    sl_adx.append(ndx - adx)
                    sl_ady.append(ndy - ady)
                    adx, ady = ndx, ndy
                    ax, ay = nx, ny

                if slides < 255:
                    sl_sl.append(slides)
                else:
                    sl_sl.append(255)
                    sl_lk.append(slides)

                if length == prev_len:
                    sl_lt.append(0)
                elif not snap_1e4:
                    if length.is_integer() and 0 <= length < 100000:
                        sl_lt.append(1)
                        sl_lk.append(int(length))
                    else:
                        sl_lt.append(2)
                        sl_lf += struct.pack("<d", length)
                else:
                    denom = sm_f32 * 100.0 * green_sv
                    beats = length / denom
                    matched = False
                    if abs(beats) < 1e6:
                        for tag, d in ((3, 4), (4, 8), (5, 3), (6, 6), (7, 12), (8, 16)):
                            k_s = round(beats * d)
                            if k_s >= 0 and abs(length - (k_s / d) * denom) < 1e-4:
                                sl_lt.append(tag)
                                sl_lk.append(k_s)
                                matched = True
                                break
                    if not matched:
                        sl_lt.append(2)
                        sl_lf += struct.pack("<d", length)
                prev_len = length
            elif kind == 8:
                sp_dur.append(o[6] - t)

    b = bytearray()
    enc_uvar(seg_n, b)
    cols["seg_n"] = bytes(b)
    cols["t_dk"] = enc_zz1(t_dk)
    if any(t_err):
        cols["t_err"] = enc_zz1(t_err)
    cols["kinds"] = bytes(kinds)
    if mode == 2:
        if cx_dx:
            cols["cx"] = enc_zz2(cx_dx)
    else:
        if s_dx:
            cx, cy, lo = split_cf2(s_dx, s_dy)
            cols["s_lo"] = lo
            cols["s_x"] = enc_zz2(cx)
            cols["s_y"] = enc_zz2(cy)
        if j_dx:
            cx, cy, lo = split_cf2(j_dx, j_dy)
            cols["j_lo"] = lo
            cols["j_x"] = enc_zz2(cx)
            cols["j_y"] = enc_zz2(cy)
        if w_x:
            cx, cy, lo = split_cf2(w_x, w_y)
            cols["w_lo"] = lo
            cols["w_x"] = enc_zz2(cx)
            cols["w_y"] = enc_zz2(cy)
    if sl_ct:
        cols["sl_ct"] = bytes(sl_ct)
        if sl_np:
            b = bytearray()
            enc_uvar(sl_np, b)
            cols["sl_np"] = bytes(b)
        if sl_red:
            cols["sl_red"] = pack_bits(sl_red)
        if sl_adx:
            cx, cy, lo = split_cf2(sl_adx, sl_ady)
            cols["sl_lo"] = lo
            cols["sl_ax"] = enc_zz2(cx)
            cols["sl_ay"] = enc_zz2(cy)
        cols["sl_sl"] = bytes(sl_sl)
        cols["sl_lt"] = bytes(sl_lt)
        if sl_lk:
            b = bytearray()
            enc_uvar(sl_lk, b)
            cols["sl_lk"] = bytes(b)
        if sl_lf:
            cols["sl_lf"] = bytes(sl_lf)
    if sp_dur:
        cols["sp"] = enc_zz1(sp_dur)
    return cols


def decode_map_cols(cols: dict[str, bytes]) -> tuple[Any, ...]:
    """Decode a beatmap from its column dictionary back into structured gameplay objects."""
    hdr = cols["hdr"]
    ver = hdr[0]
    flags = hdr[1]
    mode = flags & 3
    hp, cs, od, ar, sm, st = struct.unpack_from("<6f", hdr, 2)
    pos = 26
    if flags & 4:
        stack_len = struct.unpack_from("<f", hdr, pos)[0]
        pos += 4
    else:
        stack_len = 0.7
    n_tp, pos = dec_uvar_one(hdr, pos)
    n_obj, pos = dec_uvar_one(hdr, pos)
    k_keys = int(round(cs)) if mode == 3 and cs > 0 else 4

    # TimingPoints
    tp_f = cols["tp_f"]
    n_off_d = sum(1 for f in tp_f if not (f & 2))
    off_d, _ = dec_zz1(cols["tp_off_d"], 0, n_off_d) if n_off_d else ([], 0)
    off_fb = cols.get("tp_off_f", b"")
    bl_t = cols["tp_bl_t"]
    n_bl_i = sum(1 for t in bl_t if t in (1, 2, 3))
    bl_i, _ = dec_svar_n(cols["tp_bl_i"], 0, n_bl_i) if n_bl_i else ([], 0)
    bl_fb = cols.get("tp_bl_f", b"")
    tp_mb = cols.get("tp_m", b"")
    di = fi = bi = bf = mi = 0
    prev_off = 0
    tps = [None] * n_tp
    for idx in range(n_tp):
        f = tp_f[idx]
        uninh = 1 if (f & 1) else 0
        if f & 2:
            off = struct.unpack_from("<d", off_fb, fi)[0]
            fi += 8
        else:
            prev_off += off_d[di]
            di += 1
            off = float(prev_off)
        if f & 4:
            meter = tp_mb[mi]
            mi += 1
        else:
            meter = 4
        tg = bl_t[idx]
        if tg == 0:
            bl = -100.0
        elif tg == 1:
            bl = float(bl_i[bi])
            bi += 1
        elif tg == 2:
            bl = -100.0 / (bl_i[bi] / 100.0)
            bi += 1
        elif tg == 3:
            bl = 60000.0 / (bl_i[bi] / 10.0)
            bi += 1
        else:
            bl = struct.unpack_from("<d", bl_fb, bf)[0]
            bf += 8
        tps[idx] = (off, bl, meter, uninh)
    red_tps = [(off, bl) for off, bl, _meter, uninh in tps if uninh]
    if not red_tps:
        red_tps = [(0.0, 500.0)]

    # --- MODE 3: MANIA ---
    if mode == 3:
        n_grp, sp = dec_uvar_one(cols["seg_n"], 0)
        seg_n, _ = dec_uvar_n(cols["seg_n"], sp, len(red_tps))
        t_dk, _ = dec_zz1(cols["t_dk"], 0, n_grp)
        t_err, _ = dec_zz1(cols["t_err"], 0, n_grp) if "t_err" in cols else ([0] * n_grp, 0)
        masks_b = cols["m_mask"]
        hmasks_b = cols.get("m_hmask")
        lndk_b = cols.get("m_lndk")
        lnerr_b = cols.get("m_lnerr")
        mpos = hpos = 0
        masks = [0] * n_grp
        hmasks = [0] * n_grp
        n_holds = 0
        for i in range(n_grp):
            if k_keys <= 8:
                masks[i] = masks_b[i]
                if hmasks_b:
                    hmasks[i] = hmasks_b[i]
            else:
                masks[i], mpos = dec_uvar_one(masks_b, mpos)
                if hmasks_b:
                    hmasks[i], hpos = dec_uvar_one(hmasks_b, hpos)
            n_holds += hmasks[i].bit_count()
        lndk, _ = dec_zz1(lndk_b, 0, n_holds) if lndk_b else ([], 0)
        lnerr, _ = dec_zz1(lnerr_b, 0, n_holds) if lnerr_b else ([0] * n_holds, 0)
        objs = []
        gi = hi = 0
        for ri, cnt in enumerate(seg_n):
            ro, rb = red_tps[ri]
            pk = 0
            for _ in range(cnt):
                pk += t_dk[gi]
                t = int(ro + pk * rb / 4.0) + t_err[gi]
                mk = masks[gi]
                hm = hmasks[gi]
                gi += 1
                while mk:
                    lsb = mk & -mk
                    col = lsb.bit_length() - 1
                    mk ^= lsb
                    if hm & lsb:
                        ek = pk + lndk[hi]
                        end_t = int(ro + ek * rb / 4.0) + lnerr[hi]
                        hi += 1
                        objs.append((128, t, col, end_t))
                    else:
                        objs.append((1, t, col))
        return ver, mode, stack_len, (hp, cs, od, ar, sm, st), tps, objs

    # --- MODE 1: TAIKO ---
    if mode == 1:
        seg_n, _ = dec_uvar_n(cols["seg_n"], 0, len(red_tps))
        tk_j = cols["tk_j"]
        n_ov = sum(1 for v in tk_j if v >= 240)
        tk_ov, _ = dec_zz1(cols["tk_ov"], 0, n_ov) if n_ov else ([], 0)
        tk_err, _ = dec_zz1(cols["tk_err"], 0, n_obj) if "tk_err" in cols else ([0] * n_obj, 0)
        tk_ds = cols.get("tk_ds", b"")
        ovi = dsi = oi = 0
        objs = []
        for ri, cnt in enumerate(seg_n):
            ro, rb = red_tps[ri]
            pk = 0
            for _ in range(cnt):
                v = tk_j[oi]
                if v < 240:
                    kt, dk = divmod(v, 60)
                    kind = 1
                elif v < 244:
                    kt = v - 240
                    dk = tk_ov[ovi]
                    ovi += 1
                    kind = 1
                elif v == 244:
                    dk = tk_ov[ovi]
                    ovi += 1
                    kind = 2
                else:
                    dk = tk_ov[ovi]
                    ovi += 1
                    kind = 8
                pk += dk
                t = int(ro + pk * rb / 4.0) + tk_err[oi]
                oi += 1
                if kind == 1:
                    objs.append((1, t, kt))
                elif kind == 2:
                    slides = tk_ds[dsi]
                    dsi += 1
                    length = struct.unpack_from("<d", tk_ds, dsi)[0]
                    dsi += 8
                    if slides == 255:
                        slides, dsi = dec_uvar_one(tk_ds, dsi)
                    objs.append((2, t, slides, length))
                else:
                    dur_l, dsi = dec_svar_n(tk_ds, dsi, 1)
                    objs.append((8, t, t + dur_l[0]))
        return ver, mode, stack_len, (hp, cs, od, ar, sm, st), tps, objs

    # --- MODE 0: STD & MODE 2: CATCH ---
    seg_n, _ = dec_uvar_n(cols["seg_n"], 0, len(red_tps))
    t_dk, _ = dec_zz1(cols["t_dk"], 0, n_obj)
    t_err, _ = dec_zz1(cols["t_err"], 0, n_obj) if "t_err" in cols else ([0] * n_obj, 0)
    kinds = cols["kinds"]

    ts = [0] * n_obj
    dts = [0] * n_obj
    pt = oi = 0
    for ri, cnt in enumerate(seg_n):
        ro, rb = red_tps[ri]
        pk = 0
        for _ in range(cnt):
            pk += t_dk[oi]
            t = int(ro + pk * rb / 4.0) + t_err[oi]
            ts[oi] = t
            dts[oi] = t - pt
            pt = t
            oi += 1

    if mode == 2:
        n_cx = sum(1 for k in kinds if k in (0, 1))
        cx_dx, _ = dec_zz2(cols["cx"], 0, n_cx) if n_cx else ([], 0)
    else:
        ns = sum(1 for d in dts if d <= 115)
        nj = sum(1 for d in dts if 115 < d <= 250)
        nw = n_obj - ns - nj

        def dec_xy(prefix: str, n_it: int) -> tuple[list[int], list[int]]:
            if n_it == 0:
                return [], []
            lo, _ = unpack_nibbles(cols[prefix + "lo"], 0, n_it)
            cx, _ = dec_zz2(cols[prefix + "x"], 0, n_it)
            cy, _ = dec_zz2(cols[prefix + "y"], 0, n_it)
            return join_cf2(cx, cy, lo)

        sx, sy = dec_xy("s_", ns)
        jx, jy = dec_xy("j_", nj)
        wx, wy = dec_xy("w_", nw)

    n_sl = sum(1 for k in kinds if k == 1)
    n_sp = sum(1 for k in kinds if k == 2)
    if n_sl:
        sl_ct = cols["sl_ct"]
        n_var = sum(1 for c in sl_ct if c >= 2)
        sl_np, _ = dec_uvar_n(cols["sl_np"], 0, n_var) if n_var else ([], 0)
        pt_counts = [0] * n_sl
        vpi = tot_b = 0
        for i in range(n_sl):
            c = sl_ct[i]
            if c == 0:
                cnt = 2
            elif c == 1:
                cnt = 1
            else:
                cnt = sl_np[vpi]
                vpi += 1
            pt_counts[i] = cnt
            if c == 4:
                tot_b += cnt
        sl_red, _ = unpack_bits(cols["sl_red"], 0, tot_b) if tot_b else ([], 0)
        n_an = sum(pt_counts) - sum(sl_red)
        if n_an:
            alo, _ = unpack_nibbles(cols["sl_lo"], 0, n_an)
            ax_c, _ = dec_zz2(cols["sl_ax"], 0, n_an)
            ay_c, _ = dec_zz2(cols["sl_ay"], 0, n_an)
            adx_arr, ady_arr = join_cf2(ax_c, ay_c, alo)
        else:
            adx_arr = ady_arr = []
        sl_sl = cols["sl_sl"]
        sl_lt = cols["sl_lt"]
        n_lk = sum(1 for s in sl_sl if s == 255) + sum(
            1 for t in sl_lt if t in (1, 3, 4, 5, 6, 7, 8)
        )
        sl_lk, _ = dec_uvar_n(cols["sl_lk"], 0, n_lk) if n_lk else ([], 0)
        sl_lf = cols.get("sl_lf", b"")
    sp_dur, _ = dec_zz1(cols["sp"], 0, n_sp) if n_sp else ([], 0)

    objs = [None] * n_obj
    si = ji = wi = cxi = sli = rbi = ai = lki = lfi = spi = 0
    gti = 0
    green_sv = 1.0
    prev_len = 0.0
    px = py = 0

    for i in range(n_obj):
        t = ts[i]
        dt = dts[i]
        k = kinds[i]
        while gti < n_tp and tps[gti][0] <= t + 0.01:
            _off, _bl, _m, _u = tps[gti]
            green_sv = 1.0 if _u else (-100.0 / min(-10.0, max(-1000.0, _bl)))
            gti += 1
        if mode == 2:
            if k in (0, 1):
                px += cx_dx[cxi]
                cxi += 1
            x, y = px, 0
        else:
            if dt <= 115:
                x = px + sx[si]
                y = py + sy[si]
                si += 1
            elif dt <= 250:
                x = px + jx[ji]
                y = py + jy[ji]
                ji += 1
            else:
                x = wx[wi]
                y = wy[wi]
                wi += 1
            if k in (0, 1):
                px, py = x, y

        if k == 0:
            objs[i] = (1, t, x, y)
        elif k == 1:
            c = sl_ct[sli]
            ct = _CT_MAP[c]
            cnt = pt_counts[sli]
            is_b = c == 4
            pts = [None] * cnt
            ax, ay = x, y
            adx = ady = 0
            for q in range(cnt):
                if is_b and sl_red[rbi]:
                    rbi += 1
                    pts[q] = (ax, ay)
                    continue
                if is_b:
                    rbi += 1
                adx += adx_arr[ai]
                ady += ady_arr[ai]
                ai += 1
                ax += adx
                ay += ady
                pts[q] = (ax, ay)
            slides = sl_sl[sli]
            if slides == 255:
                slides = sl_lk[lki]
                lki += 1
            lt = sl_lt[sli]
            sli += 1
            if lt == 0:
                length = prev_len
            elif lt == 1:
                length = float(sl_lk[lki])
                lki += 1
            elif lt == 2:
                length = struct.unpack_from("<d", sl_lf, lfi)[0]
                lfi += 8
            else:
                d = _TAG_D[lt]
                ks = sl_lk[lki]
                lki += 1
                length = (ks / d) * sm * 100.0 * green_sv
            prev_len = length
            objs[i] = (2, t, x, y, ct, pts, slides, length)
        else:
            objs[i] = (8, t, t + sp_dur[spi])
            spi += 1

    return ver, mode, stack_len, (hp, cs, od, ar, sm, st), tps, objs


def verify_map(bm: dict[str, Any], decoded: tuple[Any, ...], snap_1e4: bool = False) -> float:
    """Assert decoded beatmap matches original gameplay fields; return max slider len error (px)."""
    ver, mode, stack_len, diff, tps, objs = decoded
    assert ver == (bm["ver"] & 0xFF)
    assert mode == bm["mode"]
    assert math.isclose(stack_len, bm["stack_len"], rel_tol=0, abs_tol=1e-6)
    for a, b in zip(diff, (bm["hp"], bm["cs"], bm["od"], bm["ar"], bm["sm"], bm["st"])):
        assert struct.pack("<f", a) == struct.pack("<f", b)
    assert len(tps) == len(bm["tps"])
    for (o1, b1, m1, u1), (o2, b2, m2, u2, _) in zip(tps, bm["tps"]):
        assert o1 == o2 and u1 == u2
        if u1:
            assert m1 == m2
        assert abs(b1 - b2) <= max(1e-11, abs(b2) * 1e-10)
    assert len(objs) == len(bm["objs"])
    max_len_err = 0.0
    if mode == 3:
        orig_s = sorted((o[1], o[2], o[0], o[5] if o[0] == 128 else -1) for o in bm["objs"])
        dec_s = sorted((o[1], o[2], o[0], o[3] if o[0] == 128 else -1) for o in objs)
        assert orig_s == dec_s
    elif mode == 1:
        for o_d, o_o in zip(objs, bm["objs"]):
            assert o_d[0] == o_o[0] and o_d[1] == o_o[1]
            if o_d[0] == 1:
                kt = (1 if o_o[4] & 10 else 0) | ((1 if o_o[4] & 4 else 0) << 1)
                assert o_d[2] == kt
            elif o_d[0] == 2:
                assert o_d[2] == o_o[8] and o_d[3] == o_o[9]
            else:
                assert o_d[2] == o_o[6]
    else:
        for o_d, o_o in zip(objs, bm["objs"]):
            assert o_d[0] == o_o[0] and o_d[1] == o_o[1]
            if o_d[0] == 1:
                if mode == 0:
                    assert o_d[2] == o_o[2] and o_d[3] == o_o[3]
                else:
                    assert o_d[2] == o_o[2]
            elif o_d[0] == 2:
                if mode == 0:
                    assert o_d[2] == o_o[2] and o_d[3] == o_o[3]
                else:
                    assert o_d[2] == o_o[2]
                exp_pts = o_o[7] if mode == 0 else [(px, py - o_o[3]) for px, py in o_o[7]]
                assert o_d[4] == o_o[6] and o_d[5] == exp_pts and o_d[6] == o_o[8]
                err = abs(o_d[7] - o_o[9])
                if err > max_len_err:
                    max_len_err = err
                if snap_1e4:
                    assert err < 1.0e-4, f"len err {err} >= 1e-4"
                else:
                    assert o_d[7] == o_o[9]
            else:
                assert o_d[2] == o_o[6]
    return max_len_err
