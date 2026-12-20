"""Single-file MD5-indexed .bme (BME1) container writer and reader.

File layout:
  [0..4)   magic: b"BME1"
  [4]      layout: 0=per_map_dict, 1=group_1frame, 2=group_6fam, 3=group_pcol
  [5]      flags: bit0=snap_1e4, bit1=has_dict
  [6..8)   group_size (uint16 LE)
  [8..12)  n_maps (uint32 LE, clean gameplay-encoded maps)
  [12..16) n_groups (uint32 LE)
  [16..20) n_aspire (uint32 LE, optional raw zstd-15 fallback entries)
  [20..24) dict_len (uint32 LE)
  [24..28) idx_off (uint32 LE)  -- sorted MD5 index: n_maps * (16B md5 + 4B group_id + 2B slot_id)
  [28..32) blk_off (uint32 LE)  -- group table offsets (uint64 LE * (n_groups + 1)) or frame table
  [32..36) asp_off (uint32 LE)  -- optional sorted Aspire MD5 table (16B md5 + 8B off + 4B len)
  [36..40) data_off (uint32 LE) -- compressed block payloads
  [40..]   optional zstd dictionary, MD5 index, block table, Aspire table, compressed frames
"""

from __future__ import annotations

import bisect
import random
import struct
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from threading import local
from typing import Any

import zstandard as zstd

from .codec import COL_IDX, COL_NAMES, FAMILIES_6, decode_map_cols, encode_map_cols
from .primitives import dec_uvar_n, dec_uvar_one, enc_uvar

MAGIC = b"BME1"
HEADER_FMT = "<4sBBHIIIIIIII"
HEADER_SIZE = struct.calcsize(HEADER_FMT)
LAYOUT_IDS = {"per_map": 0, "group_1frame": 1, "group_6fam": 2, "group_pcol": 3}
ID_TO_LAYOUT = {v: k for k, v in LAYOUT_IDS.items()}
_FAM_IDX = {name: fi for fi, fam in enumerate(FAMILIES_6) for name in fam}


def _pack_map_frame(cols: dict[str, bytes]) -> bytes:
    present = 0
    lens = []
    body = bytearray()
    for name in COL_NAMES:
        d = cols.get(name)
        if d:
            present |= 1 << COL_IDX[name]
            lens.append(len(d))
            body += d
    hdr = bytearray(struct.pack("<Q", present))
    enc_uvar(lens, hdr)
    return bytes(hdr) + bytes(body)


def _unpack_map_frame(buf: bytes) -> dict[str, bytes]:
    present = struct.unpack_from("<Q", buf, 0)[0]
    pos = 8
    names = []
    lens = []
    bits = present
    while bits:
        lsb = bits & -bits
        idx = lsb.bit_length() - 1
        bits ^= lsb
        names.append(COL_NAMES[idx])
        ln, pos = dec_uvar_one(buf, pos)
        lens.append(ln)
    cols: dict[str, bytes] = {}
    for name, ln in zip(names, lens):
        cols[name] = buf[pos : pos + ln]
        pos += ln
    return cols


def _pack_group_meta_and_frames(
    col_list: list[dict[str, bytes]], layout: str
) -> tuple[bytes, list[bytes]]:
    """Serialize group metadata (presence + per-map column lengths) and payload frame(s)."""
    nm = len(col_list)
    present_all = 0
    for c in col_list:
        for name in c:
            present_all |= 1 << COL_IDX[name]
    meta = bytearray()
    enc_uvar([nm], meta)
    meta += struct.pack("<Q", present_all)

    col_payloads: list[tuple[str, bytes]] = []
    bits = present_all
    while bits:
        lsb = bits & -bits
        idx = lsb.bit_length() - 1
        bits ^= lsb
        name = COL_NAMES[idx]
        ls = [len(c[name]) if name in c else 0 for c in col_list]
        enc_uvar(ls, meta)
        col_payloads.append((name, b"".join(c[name] for c in col_list if name in c)))

    if layout == "group_1frame":
        # Store meta + body inside ONE zstd frame so even metadata is compressed
        return b"", [bytes(meta) + b"".join(data for _, data in col_payloads)]
    if layout == "group_6fam":
        # Frame 0: compressed meta; Frames 1..6: homogeneous column families (omitting empty)
        fam_bufs = [bytearray() for _ in FAMILIES_6]
        for name, data in col_payloads:
            fam_bufs[_FAM_IDX[name]] += data
        frames = [bytes(meta)] + [bytes(fb) for fb in fam_bufs if fb]
        return b"", frames
    if layout == "group_pcol":
        # Frame 0: compressed meta; Frames 1..K: one frame per present column
        frames = [bytes(meta)] + [data for _, data in col_payloads]
        return b"", frames
    raise ValueError(f"Unknown layout: {layout}")


def _compress_all(items: list[bytes], level: int, dic: zstd.ZstdCompressionDict | None = None, workers: int = 8) -> list[bytes]:
    if not items:
        return []
    th = local()

    def work(batch: list[bytes]) -> list[bytes]:
        if not hasattr(th, "c"):
            th.c = zstd.ZstdCompressor(level=level, dict_data=dic, write_checksum=False)
        return [th.c.compress(x) for x in batch]

    bs = max(1, min(64, len(items) // max(1, workers * 2)))
    with ThreadPoolExecutor(max_workers=workers) as pool:
        return [
            c
            for res in pool.map(work, [items[k : k + bs] for k in range(0, len(items), bs)])
            for c in res
        ]


def write_archive(
    out_path: str | Path,
    entries: list[tuple[bytes, dict[str, Any]]],
    *,
    layout: str = "group_6fam",
    group_size: int = 64,
    snap_1e4: bool = False,
    zstd_level: int = 15,
    aspire_fallback: list[tuple[bytes, bytes]] | None = None,
    workers: int = 8,
) -> dict[str, Any]:
    """Encode clean (md5_16B, parsed_bm) entries and write a .bme container file.

    Returns a dictionary of archive statistics.
    """
    if layout not in LAYOUT_IDS:
        raise ValueError(f"Unsupported layout {layout!r}; choose from {list(LAYOUT_IDS)}")

    sorted_entries = sorted(entries, key=lambda e: (e[1]["mode"], e[1]["set_id"], e[1]["bid"]))
    n_maps = len(sorted_entries)
    col_list = [encode_map_cols(bm, snap_1e4=snap_1e4) for _, bm in sorted_entries]

    dict_bytes = b""
    dic_obj = None
    loc: list[tuple[int, int]] = [(0, 0)] * n_maps
    group_frame_counts: list[int] = []

    if layout == "per_map":
        frames_raw = [_pack_map_frame(c) for c in col_list]
        samp = random.Random(10).sample(frames_raw, min(2000, n_maps))
        dic_obj = zstd.train_dictionary(112640, [s[:32768] for s in samp], threads=4)
        dict_bytes = dic_obj.as_bytes()
        comp_frames = _compress_all(frames_raw, zstd_level, dic_obj, workers=workers)
        for i in range(n_maps):
            loc[i] = (i, 0)
            group_frame_counts.append(1)
        n_groups = n_maps
    else:
        groups_cols: list[list[dict[str, bytes]]] = []
        i = 0
        while i < n_maps:
            m = sorted_entries[i][1]["mode"]
            cur: list[dict[str, bytes]] = []
            while i < n_maps and sorted_entries[i][1]["mode"] == m and len(cur) < group_size:
                loc[i] = (len(groups_cols), len(cur))
                cur.append(col_list[i])
                i += 1
            groups_cols.append(cur)
        all_raw_frames: list[bytes] = []
        for gc in groups_cols:
            _, frms = _pack_group_meta_and_frames(gc, layout)
            all_raw_frames.extend(frms)
            group_frame_counts.append(len(frms))
        comp_frames = _compress_all(all_raw_frames, zstd_level, None, workers=workers)
        n_groups = len(groups_cols)

    # Optional Aspire raw zstd-15 fallback entries
    aspire_sorted = sorted(aspire_fallback or [], key=lambda x: x[0])
    asp_comp = _compress_all([raw for _, raw in aspire_sorted], zstd_level, None, workers=workers)

    # Build sorted MD5 index: n_maps * 22 bytes (16B md5 + u32 group_id + u16 slot_id)
    md5_rows = sorted((sorted_entries[i][0], loc[i][0], loc[i][1]) for i in range(n_maps))
    idx_blob = b"".join(struct.pack("<16sIH", h, gid, sl) for h, gid, sl in md5_rows)

    # Frame offsets inside data section
    payload = bytearray()
    frame_offs: list[int] = [0]
    for cf in comp_frames:
        payload += cf
        frame_offs.append(len(payload))
    asp_entries = bytearray()
    for (h, _raw), cf in zip(aspire_sorted, asp_comp):
        off = len(payload)
        payload += cf
        asp_entries += struct.pack("<16sQI", h, off, len(cf))

    # Group -> starting frame index table (n_groups + 1 uint32)
    grp_fidx = [0]
    for c in group_frame_counts:
        grp_fidx.append(grp_fidx[-1] + c)

    blk_blob = bytearray()
    if layout != "per_map":
        blk_blob += struct.pack(f"<{len(grp_fidx)}I", *grp_fidx)
    blk_blob += struct.pack(f"<{len(frame_offs)}Q", *frame_offs)

    idx_off = HEADER_SIZE + len(dict_bytes)
    blk_off = idx_off + len(idx_blob)
    asp_off = blk_off + len(blk_blob)
    data_off = asp_off + len(asp_entries)

    flags = (1 if snap_1e4 else 0) | (2 if dict_bytes else 0)
    header = struct.pack(
        HEADER_FMT,
        MAGIC,
        LAYOUT_IDS[layout],
        flags,
        group_size,
        n_maps,
        n_groups,
        len(aspire_sorted),
        len(dict_bytes),
        idx_off,
        blk_off,
        asp_off,
        data_off,
    )

    out_path = Path(out_path)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("wb") as f:
        f.write(header)
        if dict_bytes:
            f.write(dict_bytes)
        f.write(idx_blob)
        f.write(blk_blob)
        if asp_entries:
            f.write(asp_entries)
        f.write(payload)

    total_size = out_path.stat().st_size
    return {
        "path": str(out_path),
        "layout": layout,
        "group_size": group_size,
        "snap_1e4": snap_1e4,
        "zstd_level": zstd_level,
        "n_maps": n_maps,
        "n_groups": n_groups,
        "n_aspire": len(aspire_sorted),
        "dict_bytes": len(dict_bytes),
        "md5_index_bytes": len(idx_blob),
        "table_bytes": len(blk_blob) + len(asp_entries),
        "payload_bytes": len(payload),
        "total_bytes": total_size,
    }


class BeatmapArchive:
    """Reader for .bme (BME1) archives with O(log N) MD5 lookup."""

    def __init__(self, path: str | Path) -> None:
        self._path = Path(path)
        self._data = self._path.read_bytes()
        (
            magic,
            layout_id,
            flags,
            group_size,
            n_maps,
            n_groups,
            n_aspire,
            dict_len,
            idx_off,
            blk_off,
            asp_off,
            data_off,
        ) = struct.unpack_from(HEADER_FMT, self._data, 0)
        if magic != MAGIC:
            raise ValueError(f"Invalid magic: {magic!r}")
        self.layout = ID_TO_LAYOUT[layout_id]
        self.snap_1e4 = bool(flags & 1)
        self.group_size = group_size
        self.n_maps = n_maps
        self.n_groups = n_groups
        self.n_aspire = n_aspire
        self._data_off = data_off

        if dict_len:
            dic = zstd.ZstdCompressionDict(self._data[HEADER_SIZE : HEADER_SIZE + dict_len])
            self._zdec = zstd.ZstdDecompressor(dict_data=dic)
        else:
            self._zdec = zstd.ZstdDecompressor()

        # Load MD5 index into compact sorted parallel arrays
        self._md5s = [b""] * n_maps
        self._locs = [(0, 0)] * n_maps
        p = idx_off
        for i in range(n_maps):
            h, gid, sl = struct.unpack_from("<16sIH", self._data, p)
            self._md5s[i] = h
            self._locs[i] = (gid, sl)
            p += 22

        # Group/frame tables
        bp = blk_off
        if self.layout != "per_map":
            self._grp_fidx = struct.unpack_from(f"<{n_groups + 1}I", self._data, bp)
            bp += 4 * (n_groups + 1)
            n_frames = self._grp_fidx[-1]
        else:
            self._grp_fidx = ()
            n_frames = n_groups
        self._frame_offs = struct.unpack_from(f"<{n_frames + 1}Q", self._data, bp)

        # Optional Aspire fallback MD5 table
        self._asp_md5s = []
        self._asp_spans = []
        ap = asp_off
        for _ in range(n_aspire):
            h, off, ln = struct.unpack_from("<16sQI", self._data, ap)
            self._asp_md5s.append(h)
            self._asp_spans.append((off, ln))
            ap += 28

    def _norm_md5(self, md5: bytes | str) -> bytes:
        if isinstance(md5, str):
            md5 = bytes.fromhex(md5)
        if len(md5) != 16:
            raise ValueError("MD5 must be 16 raw bytes or 32 hex chars")
        return md5

    def _read_frame(self, fi: int) -> bytes:
        s = self._data_off + self._frame_offs[fi]
        e = self._data_off + self._frame_offs[fi + 1]
        return self._zdec.decompress(self._data[s:e])

    def get_raw_cols(self, md5: bytes | str) -> dict[str, bytes] | None:
        h = self._norm_md5(md5)
        j = bisect.bisect_left(self._md5s, h)
        if j >= self.n_maps or self._md5s[j] != h:
            return None
        gid, slot = self._locs[j]
        if self.layout == "per_map":
            return _unpack_map_frame(self._read_frame(gid))

        f0 = self._grp_fidx[gid]
        f1 = self._grp_fidx[gid + 1]

        if self.layout == "group_1frame":
            buf = self._read_frame(f0)
            nm, pos = dec_uvar_one(buf, 0)
            present_all = struct.unpack_from("<Q", buf, pos)[0]
            pos += 8
            meta = []
            bits = present_all
            while bits:
                lsb = bits & -bits
                idx = lsb.bit_length() - 1
                bits ^= lsb
                ls, pos = dec_uvar_n(buf, pos, nm)
                meta.append((COL_NAMES[idx], sum(ls[:slot]), ls[slot], sum(ls)))
            cols: dict[str, bytes] = {}
            base = pos
            for name, off, ln, tot in meta:
                if ln:
                    cols[name] = buf[base + off : base + off + ln]
                base += tot
            return cols

        meta_buf = self._read_frame(f0)
        nm, pos = dec_uvar_one(meta_buf, 0)
        present_all = struct.unpack_from("<Q", meta_buf, pos)[0]
        pos += 8
        col_meta: list[tuple[str, int, int, int]] = []
        bits = present_all
        while bits:
            lsb = bits & -bits
            idx = lsb.bit_length() - 1
            bits ^= lsb
            ls, pos = dec_uvar_n(meta_buf, pos, nm)
            col_meta.append((COL_NAMES[idx], sum(ls[:slot]), ls[slot], sum(ls)))

        if self.layout == "group_pcol":
            cols = {}
            for ci, (name, off, ln, _tot) in enumerate(col_meta):
                if ln:
                    buf = self._read_frame(f0 + 1 + ci)
                    cols[name] = buf[off : off + ln]
            return cols

        # group_6fam: decompress only families that contain at least one non-empty column for this map
        fam_cols: dict[int, list[tuple[str, int, int, int]]] = {}
        for item in col_meta:
            fi = _FAM_IDX[item[0]]
            fam_cols.setdefault(fi, []).append(item)
        present_fams = sorted(fam_cols)
        assert len(present_fams) == (f1 - f0 - 1)
        cols = {}
        for ord_i, fi in enumerate(present_fams):
            items = fam_cols[fi]
            if not any(ln for _, _, ln, _ in items):
                continue
            buf = self._read_frame(f0 + 1 + ord_i)
            base = 0
            for name, off, ln, tot in items:
                if ln:
                    cols[name] = buf[base + off : base + off + ln]
                base += tot
        return cols

    def get(self, md5: bytes | str) -> tuple[str, Any] | None:
        """Look up a beatmap by MD5.

        Returns ("gameplay", decoded_tuple), ("aspire_raw", raw_osu_bytes), or None.
        """
        cols = self.get_raw_cols(md5)
        if cols is not None:
            return "gameplay", decode_map_cols(cols)
        if self._asp_md5s:
            h = self._norm_md5(md5)
            j = bisect.bisect_left(self._asp_md5s, h)
            if j < self.n_aspire and self._asp_md5s[j] == h:
                off, ln = self._asp_spans[j]
                s = self._data_off + off
                return "aspire_raw", self._zdec.decompress(self._data[s : s + ln])
        return None
