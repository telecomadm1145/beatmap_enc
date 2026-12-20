# beatmap_enc

针对 osu! 谱面（`.osu`）的**玩法等价列式压缩格式（SOAv2）与 MD5 检索容器（BME1）**研究与参考实现。

- 丢弃非玩法内容（Storyboard、编辑器配置、配色、元数据、std 音效串、无操作绿线 TimingPoints）。
- 拒绝 Aspire/异常谱面（也支持可选的原始 `zstd-15` 回退存储）。
- 利用 `std / taiko / catch / mania` 各自真实解码规则压缩（对照 osu!lazer `BeatmapConverter`）。
- 附带按 `16B MD5` 排序的二分检索索引（`22 B/map`），支持快速单图随机读取。
- 在 `server-074-fixed.zip`（**19,977 张 / 873.81 MiB raw / 218.19 MiB zip**）上实现 **16.4×–17.2×** 压缩比（`exact_f64` **49.88–50.36 MiB**，`snap_1e4` **48.14–48.91 MiB**），并完成 **19,892/19,892 全量往返校验**。

---

## 快速上手

```bash
pip install -r requirements.txt

# 打包为 .bme 容器（默认：grp=64, 6-fam, exact_f64, 拒绝 Aspire）
python scripts/pack.py path/to/server-074-fixed.zip out.bme

# 可选：启用 snap_1e4 (<1e-4 px)、逐列帧 (group_pcol) 及 Aspire 回退
python scripts/pack.py path/to/server-074-fixed.zip out.bme \
  --layout group_pcol --group-size 64 --snap-1e4 --aspire-mode fallback

# 全量校验 + 3,000 次随机 MD5 检索基准测试
python scripts/verify.py out.bme --zip path/to/server-074-fixed.zip
```

Python API：

```python
from beatmap_enc import BeatmapArchive

arch = BeatmapArchive("out.bme")
res = arch.get("0123456789abcdef0123456789abcdef")
# ("gameplay", (ver, mode, stack_len, (hp, cs, od, ar, sm, st), tps, objs))
# 或 ("aspire_raw", raw_osu_bytes) / None
```

---

## 核心实测对比

数据集：`server-074-fixed.zip`（干净集 **19,892 张 / 827.10 MiB raw / 211.97 MiB zip**；拒绝 **85 张 Aspire**，原始 `46.70 MiB`，回退 `zstd-15` 仅 `2.85 MiB`）。完整数据见 [benchmarks/summary.md](benchmarks/summary.md) 与 [benchmarks/results.json](benchmarks/results.json)。

| 方案 | 语义级别 | 体积 (MiB) | 压缩比 (vs raw) | 单图 `zdec p50` | 备注 |
|---|---|---:|---:|---:|---|
| 原始 ZIP (`deflate-4`) | 字节级无损 | 218.19 | 4.00× | 104 µs | 19,977 张基线 |
| `raw zstd-15+dict` | 字节级无损 | 167.09 | 5.23× | 38.7 µs | 最快字节级单图 |
| `setgrp 256K zstd-15` | 字节级无损 | 161.31 | 5.42× | 208.4 µs | 按 BeatmapSet 分组 |
| `solid lf zstd-19` | 字节级无损 | 147.87 | 5.91× | — | 全库下界 |
| `SOAv2 per-map z15+dict` | `exact_f64` | 56.98 | 14.51× | **11.9 µs** | 含 MD5 索引；支持增量写入 |
| `SOAv2 grp=64 6-fam z15` | `exact_f64` | **50.36** | **16.42×** | ~361 µs* | 含 MD5 索引；推荐默认 |
| `SOAv2 grp=64 pcol z15` | `exact_f64` | **49.88** | **16.58×** | <361 µs* | 可按列按需解压 |
| `SOAv2 grp=64 pcol z15` | `snap_1e4` | **48.53** *(落盘 49.02)* | **17.04×** *(16.87×)* | `p50=601.5 µs`* | 真实 `.bme` 端到端校验通过 |
| `SOAv2 grp=256 pcol z15` | `snap_1e4` | **48.14** | **17.18×** | ~1.57 ms* | 冷归档极限 |
| `SOAv2 + 神经 Hybrid` (估) | `exact_f64` / `snap_1e4` | ~46.3 / ~45.2 | ~17.9× / ~18.3× | 需定点批解 | 含 1.06 MiB int8 模型 + MD5 索引 |

*\* `group_pcol` (`grp=64`, `snap_1e4`, reject) 真实 `.bme` 落盘 **49.022 MiB**（含元数据帧与块表），打开 `0.020 s`，`get_raw_cols(md5)` `p50=601.5 µs / p95=1070.0 µs / p99=1538.6 µs`；`group_6fam` (`grp=64`, `exact_f64`, 含 85 张 Aspire 回退) 真实落盘 **53.687 MiB**，`p50=643.2 µs`。其余带 `*` 为内存 `1-frame` 解压基准。*

---

## 编解码设计要点

1. **TimingPoints 裁剪**：仅保留改变 BPM/`meter` 的红线和改变有效 SV 的绿线（去掉 **52.4%** 无操作绿线）。
2. **红线分段 1/4 节拍网格**：时间戳按红线分段记录 `(dk, err)`，保持 **0 ms 精确整数往返**（省 `3.56 MiB`），彻底避免解码前不知道何时切红线的问题。
3. **分模式规则**：
   - **std (Mode 0)**：按 `dt` 分桶（`<=115ms`、`115..250ms`、`>250ms` 存绝对坐标）+ `cf_shift=2` 高低位拆面；Bezier 红点 1-bit 标记；`L` 滑条去共线点；滑条锚点二阶差分；支持 `exact_f64` 或 `snap_1e4` 节拍比例长度编码。
   - **taiko (Mode 1)**：丢弃 `x, y` 与鼓条路径；`Hit` 仅存 2-bit (`kat`/`big`) 并用联合字节 `(kt*60 + dk)`（271.3 KiB / 985 张）。
   - **catch (Mode 2)**：丢弃 `y`（`LegacyConvertedY` 仅编辑器用）；香蕉雨仅存 `(t, dur)`；`JuiceStream` 相对 `y - y_obj` 平移不变存储；保留 `format_version`（`< v8` 影响 `TickDistanceMultiplier`）。
   - **mania (Mode 3)**：丢弃 `y / AR / StackLeniency / SM / ST`；`x` 折叠为列号，同时间戳打包和弦位掩码，LN 结束时间使用节拍网格编码（按列序对齐，确保与掩码解码一致）。
4. **分组固实分帧**：同模式内按 32/64 张分组后，将同质列合并为 6 个帧（`group_6fam`）或逐列帧（`group_pcol`），避免 Zstd 在 128 KiB 块内混用 FSE/Huffman 表（`grp=64` 比 `1-frame` 再省 **2.99 MiB**）。
5. **BME1 容器布局**：`[header 40B][optional zstd dict][sorted MD5 index 22B/map][group/frame offset tables][optional Aspire fallback table][zstd payloads]`。

---

## 神经网络混合压缩实验（RTX 5060）

`std (x, y)`（`21.05 MiB`）与 `std` 非红滑条锚点（`13.91 MiB`）合占核心体积的 **75.9%**。按 `BeatmapSetID` 严格 90/10 切分训练/验证（零同曲泄露），并在 CPU 上验证了 **32-bit 整数算术编码（量化 CDF=4096）**的比特级往返一致（128 物件 → 250 B）：

- `HybridGRU(d192, L2)`（`0.59 MiB` int8，含 4 向翻转增强、上条滑条终点、下个 `dt`/`kind`）：`15.638 → 14.235 b/obj`（毛收益 `-1.89 MiB`，净收益 **`-1.30 MiB`**）。
- `AnchorMLP(h256)`（`0.47 MiB` int8，已知 `ct/len/npts/prev`）：`15.039 → 12.551 b/anchor`（毛收益 `-2.30 MiB`，净收益 **`-1.83 MiB`**）。
- 合计净省约 **`3.13 MiB`**（10× 语料规模时固定权重摊薄后收益更大）。

实验复现脚本见 [scripts/neural_hybrid_probe.py](scripts/neural_hybrid_probe.py)。

---

## 目录结构

```text
beatmap_enc/
├── beatmap_enc/
│   ├── __init__.py
│   ├── parser.py      # .osu 解析与 Aspire 过滤规则
│   ├── primitives.py  # varint / zigzag 拆面 / bitpack / nibble / cf2
│   ├── codec.py       # SOAv2 四模式编解码与往返校验
│   └── container.py   # BME1 单文件容器与排序 MD5 索引读写
├── scripts/
│   ├── pack.py        # 打包 CLI
│   ├── verify.py      # 校验与随机 MD5 压测 CLI
│   ├── bench_baseline.py
│   ├── probe_modes123.py
│   └── neural_hybrid_probe.py
├── benchmarks/
│   ├── summary.md     # 完整中文实测报告
│   └── results.json   # 结构化实测数据
├── requirements.txt
└── README.md
```

---

## 注意事项

- **Aspire/转换图**：默认模式为原生模式（`mode 0/1/2/3` 各自播放）。若要将 `mode 0` 谱面转换给 `taiko` 游玩，需注意 `TaikoBeatmapConverter` 依赖滑条 `edgeSounds` 与高精度 `distance`（`1e-2~1e-6`），不应开启 `snap_1e4` 或丢弃 `edgeSounds`。
- **可选字段开销**（基于 `exact_f64 soa256 zstd-9`）：`+kiai` `+0.04 MiB`、`+breaks` `+0.07 MiB`、`+newCombo` `+0.80 MiB`、`+std_hitSound` `+2.31 MiB`。
- **生产部署**：`SOAv2 (grp=64, 6-fam/pcol) + zstd-15` 无 ML 依赖、全库解压 < 0.2 s，推荐作为线上默认方案；神经网络分支适合冷归档或大规模语料（需定点/int8 推理确保跨平台 CDF 比特一致）。
