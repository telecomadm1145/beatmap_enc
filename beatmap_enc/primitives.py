"""Low-level binary encoding primitives for SOAv2 beatmap streams."""

from __future__ import annotations


def enc_uvar(vals: list[int] | tuple[int, ...], out: bytearray) -> None:
    for u in vals:
        while u >= 0x80:
            out.append((u & 0x7F) | 0x80)
            u >>= 7
        out.append(u)


def dec_uvar_one(buf: bytes | memoryview, pos: int) -> tuple[int, int]:
    val = 0
    shift = 0
    while True:
        b = buf[pos]
        pos += 1
        val |= (b & 0x7F) << shift
        if b < 0x80:
            return val, pos
        shift += 7


def dec_uvar_n(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    out = [0] * n
    for i in range(n):
        val = 0
        shift = 0
        while True:
            b = buf[pos]
            pos += 1
            val |= (b & 0x7F) << shift
            if b < 0x80:
                out[i] = val
                break
            shift += 7
    return out, pos


def enc_svar(vals: list[int] | tuple[int, ...], out: bytearray) -> None:
    for v in vals:
        u = (v << 1) if v >= 0 else ((-v << 1) - 1)
        while u >= 0x80:
            out.append((u & 0x7F) | 0x80)
            u >>= 7
        out.append(u)


def dec_svar_n(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    out = [0] * n
    for i in range(n):
        val = 0
        shift = 0
        while True:
            b = buf[pos]
            pos += 1
            val |= (b & 0x7F) << shift
            if b < 0x80:
                out[i] = (val >> 1) ^ -(val & 1)
                break
            shift += 7
    return out, pos


def enc_zz1(vals: list[int]) -> bytes:
    """Zigzag 1-byte fast-path with overflow uvarint stream."""
    lo = bytearray(len(vals))
    ov: list[int] = []
    for i, v in enumerate(vals):
        u = (v << 1) if v >= 0 else ((-v << 1) - 1)
        if u < 255:
            lo[i] = u
        else:
            lo[i] = 255
            ov.append(u - 255)
    if not ov:
        return b"\x00" + bytes(lo)
    ob = bytearray()
    enc_uvar(ov, ob)
    return b"\x01" + bytes(lo) + bytes(ob)


def dec_zz1(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    flag = buf[pos]
    pos += 1
    lo = buf[pos : pos + n]
    pos += n
    out = [0] * n
    if flag == 0:
        for i in range(n):
            u = lo[i]
            out[i] = (u >> 1) ^ -(u & 1)
        return out, pos
    for i in range(n):
        u = lo[i]
        if u == 255:
            val = 0
            shift = 0
            while True:
                b = buf[pos]
                pos += 1
                val |= (b & 0x7F) << shift
                if b < 0x80:
                    break
                shift += 7
            u = 255 + val
        out[i] = (u >> 1) ^ -(u & 1)
    return out, pos


def enc_zz2(vals: list[int]) -> bytes:
    """Zigzag byte-transposed (lo plane, optional hi plane, optional overflow uvarint)."""
    n = len(vals)
    lo = bytearray(n)
    hi = bytearray(n)
    any_hi = False
    ov: list[int] = []
    for i, v in enumerate(vals):
        u = (v << 1) if v >= 0 else ((-v << 1) - 1)
        lo[i] = u & 0xFF
        h = u >> 8
        if h:
            any_hi = True
            if h < 255:
                hi[i] = h
            else:
                hi[i] = 255
                ov.append(h - 255)
    if not any_hi:
        return b"\x00" + bytes(lo)
    if not ov:
        return b"\x01" + bytes(lo) + bytes(hi)
    ob = bytearray()
    enc_uvar(ov, ob)
    return b"\x02" + bytes(lo) + bytes(hi) + bytes(ob)


def dec_zz2(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    flag = buf[pos]
    pos += 1
    lo = buf[pos : pos + n]
    pos += n
    out = [0] * n
    if flag == 0:
        for i in range(n):
            u = lo[i]
            out[i] = (u >> 1) ^ -(u & 1)
        return out, pos
    hi = buf[pos : pos + n]
    pos += n
    if flag == 1:
        for i in range(n):
            u = lo[i] | (hi[i] << 8)
            out[i] = (u >> 1) ^ -(u & 1)
        return out, pos
    for i in range(n):
        h = hi[i]
        if h == 255:
            val = 0
            shift = 0
            while True:
                b = buf[pos]
                pos += 1
                val |= (b & 0x7F) << shift
                if b < 0x80:
                    break
                shift += 7
            h = 255 + val
        u = lo[i] | (h << 8)
        out[i] = (u >> 1) ^ -(u & 1)
    return out, pos


def pack_bits(bits: list[int]) -> bytes:
    out = bytearray((len(bits) + 7) >> 3)
    for i, b in enumerate(bits):
        if b:
            out[i >> 3] |= 1 << (i & 7)
    return bytes(out)


def unpack_bits(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    nbytes = (n + 7) >> 3
    raw = buf[pos : pos + nbytes]
    return [(raw[i >> 3] >> (i & 7)) & 1 for i in range(n)], pos + nbytes


def pack_nibbles(vals: list[int]) -> bytes:
    n = len(vals)
    out = bytearray((n + 1) >> 1)
    for i in range(0, n, 2):
        hi = vals[i + 1] if i + 1 < n else 0
        out[i >> 1] = (vals[i] & 0xF) | ((hi & 0xF) << 4)
    return bytes(out)


def unpack_nibbles(buf: bytes | memoryview, pos: int, n: int) -> tuple[list[int], int]:
    nbytes = (n + 1) >> 1
    raw = buf[pos : pos + nbytes]
    out = [0] * n
    for i in range(nbytes):
        b = raw[i]
        out[i * 2] = b & 0xF
        if i * 2 + 1 < n:
            out[i * 2 + 1] = (b >> 4) & 0xF
    return out, pos + nbytes


def split_cf2(xs: list[int], ys: list[int]) -> tuple[list[int], list[int], bytes]:
    """Split (x, y) into coarse (>>2) and packed 4-bit fine ((x&3)|((y&3)<<2))."""
    cx = [x >> 2 for x in xs]
    cy = [y >> 2 for y in ys]
    lo = pack_nibbles([(xs[i] & 3) | ((ys[i] & 3) << 2) for i in range(len(xs))])
    return cx, cy, lo


def join_cf2(cx: list[int], cy: list[int], lo: list[int]) -> tuple[list[int], list[int]]:
    xs = [(cx[i] << 2) | (lo[i] & 3) for i in range(len(cx))]
    ys = [(cy[i] << 2) | ((lo[i] >> 2) & 3) for i in range(len(cy))]
    return xs, ys
