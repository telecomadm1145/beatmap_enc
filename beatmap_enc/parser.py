"""osu! (.osu) gameplay-field parser and Aspire/abnormal beatmap rejection."""

from __future__ import annotations

import math
import re
from typing import Any

BOM = b"\xef\xbb\xbf"
_SEC_RE = re.compile(rb"(?m)^\[([^\r\n]+)\]\s*\r?$")


def parse_beatmap_bytes(raw_bytes: bytes, bid: int = 0) -> dict[str, Any]:
    """Parse gameplay-relevant fields from raw .osu file bytes.

    Preserves format version, mode, StackLeniency, Difficulty (HP/CS/OD/AR/SM/ST),
    breaks, gameplay-active TimingPoints (BPM/meter changes and effective SV changes),
    and HitObjects normalized per mode.
    """
    body = raw_bytes[3:] if raw_bytes.startswith(BOM) else raw_bytes
    norm = body.replace(b"\r\n", b"\n")
    nl = norm.find(b"\n")
    first = norm[:nl].strip() if nl != -1 else norm.strip()
    m_ver = re.search(rb"v(\d+)", first)
    ver = int(m_ver[1]) if m_ver else 14

    matches = list(_SEC_RE.finditer(norm))
    secs: dict[bytes, bytes] = {}
    for j, m in enumerate(matches):
        end = matches[j + 1].start() if j + 1 < len(matches) else len(norm)
        secs[m.group(1)] = norm[m.end() : end]

    gen = secs.get(b"General", b"")
    mm = re.search(rb"(?m)^Mode:\s*(\d+)", gen)
    mode = int(mm[1]) if mm else 0
    msl = re.search(rb"(?m)^StackLeniency:\s*([^\s]+)", gen)
    try:
        stack_len = float(msl[1]) if msl else 0.7
    except ValueError:
        stack_len = 0.7

    diff = secs.get(b"Difficulty", b"")

    def get_f(key: bytes, default: float) -> float:
        m = re.search(rb"(?m)^" + key + rb":\s*([^\s]+)", diff)
        if not m:
            return default
        try:
            return float(m[1])
        except ValueError:
            return default

    hp = get_f(b"HPDrainRate", 5.0)
    cs = get_f(b"CircleSize", 5.0)
    od = get_f(b"OverallDifficulty", 5.0)
    ar = get_f(b"ApproachRate", od)
    sm = get_f(b"SliderMultiplier", 1.4)
    st = get_f(b"SliderTickRate", 1.0)
    k_keys = int(round(cs)) if mode == 3 and cs > 0 else 4

    meta = secs.get(b"Metadata", b"")
    ms = re.search(rb"(?m)^BeatmapSetID:\s*(-?\d+)", meta)
    set_id = int(ms[1]) if ms else -1

    # Break periods (stored optionally; not included in default core container)
    breaks: list[tuple[int, int]] = []
    for line in secs.get(b"Events", b"").splitlines():
        ls = line.strip()
        if ls.startswith((b"2,", b"Break,")):
            p = ls.split(b",")
            if len(p) >= 3:
                try:
                    breaks.append((int(p[1]), int(p[2])))
                except ValueError:
                    pass

    # TimingPoints: filter to gameplay-active BPM/meter & effective SV changes
    raw_tps = []
    for line in secs.get(b"TimingPoints", b"").splitlines():
        ls = line.strip()
        if not ls:
            continue
        p = ls.split(b",")
        if len(p) < 2:
            continue
        try:
            off = float(p[0])
            bl = float(p[1])
        except ValueError:
            continue
        if not math.isfinite(off):
            continue
        meter = int(p[2]) if len(p) >= 3 and p[2].lstrip(b"-").isdigit() else 4
        uninh = (int(p[6]) != 0) if len(p) >= 7 and p[6].lstrip(b"-").isdigit() else (bl > 0)
        eff = int(p[7]) if len(p) >= 8 and p[7].lstrip(b"-").isdigit() else 0
        kiai = eff & 1
        raw_tps.append((off, bl, meter, uninh, kiai))

    gp_tps = []
    last_red_bl = None
    last_red_meter = None
    last_sv = 1.0
    for off, bl, meter, uninh, kiai in raw_tps:
        if uninh:
            if not math.isfinite(bl):
                gp_tps.append((off, bl, meter, 1, kiai))
                last_red_bl = bl
                last_red_meter = meter
                last_sv = 1.0
                continue
            if bl == last_red_bl and meter == last_red_meter and last_sv == 1.0:
                continue
            gp_tps.append((off, bl, meter, 1, kiai))
            last_red_bl = bl
            last_red_meter = meter
            last_sv = 1.0
        else:
            if not math.isfinite(bl):
                sv = 1.0
            else:
                sv = -100.0 / min(-10.0, max(-1000.0, bl)) if bl < 0 else 1.0
            if sv == last_sv:
                continue
            gp_tps.append((off, bl, meter, 0, kiai))
            last_sv = sv

    # HitObjects
    objs = []
    for line in secs.get(b"HitObjects", b"").splitlines():
        ls = line.strip()
        if not ls:
            continue
        p = ls.split(b",")
        if len(p) < 5:
            continue
        try:
            x = int(p[0])
            y = int(p[1])
            t = int(p[2])
            ty = int(p[3])
            hs = int(p[4])
        except ValueError:
            x = int(round(float(p[0])))
            y = int(round(float(p[1])))
            t = int(round(float(p[2])))
            ty = int(p[3])
            hs = int(p[4])
        kind = ty & (1 | 2 | 8 | 128)
        if kind == 1:
            if mode == 3:
                col = max(0, min(k_keys - 1, (x * k_keys) // 512))
                objs.append((1, t, col, ty, hs))
            elif mode == 1:
                objs.append((1, t, 0, ty, hs))
            else:
                objs.append((1, t, x, y, ty, hs))
        elif kind == 2:
            cp = p[5].split(b"|")
            ct = cp[0][:1]
            pts = []
            for pt_b in cp[1:]:
                ab = pt_b.split(b":")
                if len(ab) == 2:
                    try:
                        pts.append((int(ab[0]), int(ab[1])))
                    except ValueError:
                        pts.append((int(round(float(ab[0]))), int(round(float(ab[1])))))
            # Exact collinear interior point removal for linear (L) sliders
            if ct == b"L" and len(pts) >= 2:
                full = [(x, y)] + pts
                keep = [full[0]]
                for q in range(1, len(full) - 1):
                    x0, y0 = keep[-1]
                    x1, y1 = full[q]
                    x2, y2 = full[q + 1]
                    if (x1 - x0) * (y2 - y1) == (y1 - y0) * (x2 - x1) and (
                        (x1 - x0) * (x2 - x1) + (y1 - y0) * (y2 - y1) >= 0
                    ):
                        continue
                    keep.append(full[q])
                keep.append(full[-1])
                pts = keep[1:]
            slides = int(p[6]) if len(p) >= 7 else 1
            try:
                length = float(p[7]) if len(p) >= 8 else 100.0
            except ValueError:
                length = 100.0
            objs.append((2, t, x, y, ty, hs, ct, pts, slides, length))
        elif kind == 8:
            end_t = int(p[5]) if len(p) >= 6 else t
            objs.append((8, t, x, y, ty, hs, end_t))
        elif kind == 128:
            col = max(0, min(k_keys - 1, (x * k_keys) // 512))
            end_s = p[5].split(b":", 1)[0] if len(p) >= 6 else b"0"
            end_t = int(end_s) if end_s.lstrip(b"-").isdigit() else t
            objs.append((128, t, col, ty, hs, end_t))

    return {
        "bid": bid,
        "set_id": set_id,
        "ver": ver,
        "mode": mode,
        "stack_len": stack_len,
        "hp": hp,
        "cs": cs,
        "od": od,
        "ar": ar,
        "sm": sm,
        "st": st,
        "k_keys": k_keys,
        "breaks": breaks,
        "tps": gp_tps,
        "objs": objs,
    }


def aspire_reason(bm: dict[str, Any]) -> str | None:
    """Return a short rejection reason string for Aspire/abnormal maps, else None."""
    for off, bl, meter, uninh, _kiai in bm["tps"]:
        if not math.isfinite(off) or not math.isfinite(bl):
            return "tp_nonfinite"
        if meter <= 0 or meter > 64:
            return "tp_bad_meter"
        if uninh and (bl < 1.0 or bl > 60000.0):
            return "tp_extreme_bpm"
        if not uninh and (bl >= 0 or bl < -10000.0 or bl > -1.0):
            return "tp_bad_sv"
    for v in (bm["hp"], bm["cs"], bm["od"], bm["ar"], bm["sm"], bm["st"], bm["stack_len"]):
        if not math.isfinite(v):
            return "diff_nonfinite"
    if bm["sm"] <= 0 or bm["sm"] > 20:
        return "diff_bad_sm"
    for o in bm["objs"]:
        kind, t = o[0], o[1]
        if t < -10000 or t > 86400000:
            return "ho_bad_time"
        if bm["mode"] == 3 and kind not in (1, 128):
            return "mania_non_note"
        if bm["mode"] in (0, 2) and kind in (1, 2):
            if o[2] < -512 or o[2] > 1024 or o[3] < -512 or o[3] > 896:
                return "ho_oob_xy"
        if kind == 2:
            if len(o[7]) > 2000:
                return "sl_bomb_pts"
            if o[8] <= 0 or o[8] > 500:
                return "sl_bad_slides"
            if not math.isfinite(o[9]) or o[9] < 0 or o[9] > 1e6:
                return "sl_bad_len"
            if o[6] not in (b"L", b"P", b"B", b"C"):
                return "sl_bad_curve"
            for px, py in o[7]:
                if px < -2048 or px > 2560 or py < -2048 or py > 2432:
                    return "sl_oob_anchor"
        elif kind == 8 and (o[6] < t or o[6] - t > 600000):
            return "sp_bad_dur"
        elif kind == 128 and (o[5] < t or o[5] - t > 600000):
            return "ln_bad_dur"
    return None


def is_aspire(bm: dict[str, Any]) -> bool:
    """Return True if the beatmap should be rejected as Aspire/abnormal."""
    return aspire_reason(bm) is not None
