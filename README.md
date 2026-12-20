# beatmap_enc

针对 osu! 谱面（`.osu`）的**玩法等价列式 + CABAC 几何压缩格式（SOAv3 / SOAv2）与 MD5 检索容器（BME2 / BME1）**，以 **C# / .NET 10** 作为参考实现（唯一外部依赖：`ZstdSharp.Port`；`Brotli-11` 使用 .NET 10 原生 `System.IO.Compression.BrotliEncoder`）。

- 丢弃非玩法内容（Storyboard、编辑器配置、配色、元数据、无操作绿线 TimingPoints、原生模式下冗余音效串）。
- 拒绝 Aspire/异常谱面（也支持 `--aspire fallback` 回退存储原始 `.osu`）。
- 利用 `std / taiko / catch / mania` 各自真实解码规则压缩（对照 `g0v0` / osu!lazer `BeatmapConverter`）。
- **SOAv3 / BME2 压缩优化**（较 SOAv2 再降 **13–19%**，零神经网络权重、全量无损）：
  - **Mode 0 统一 32-bit 二进制区间编码（CABAC）**：含 11 KiB 语料静态先验表 + 每图惰性初始化 PAQ 逻辑混合、多物件 D4 翻转 LZ77 序列续接、真实 `P(2)`/`L(1)` 滑条尾与出口切向量追踪、11 档圆壳 `Y | X, R_est` 预测与屏幕边界截断、同图 `D4-256` 规范化滑条形状 LRU 缓存、`L(1)` 八分圆壳预测、`P(2)` 弦优先 + Paeth 三切变精确整数旋转圆弧矢高预测、`B` 红锚点速度重置，以及自适应节拍时间流与滑条重复/长度标签统一编码。
  - **独立 per-map CABAC 切片**：`std_cabac` 存为原始熵编码流，在 `GroupPcol` 中对任意单图均 `O(1)` 切片直读，无需解压同组其余谱面的空间数据。
  - **TimingPoints 红绿分拆**：顺序完全保真，绿线对齐红线 `D=4` 节拍网格 + `16-LRU` 精确 `BeatLength` 缓存。
  - **精确 `f64` 滑条长度**：`32-LRU`（命中率 91.8%）+ 精确 `f64`/`f32` 节拍对齐。
  - **Mania 专项优化**：按 `(KeyCount, SetID, BeatmapID)` 分组 + `m_hbits` 子集位编码（仅对活跃轨输出 1 bit）。
  - **后端支持**：默认 .NET 10 原生 `Brotli-11`，也支持 `--backend zstd`（极速低延迟）。
- 支持 **`--keep-converts`**：精确保留跨模式转换（`mode 0 → taiko / catch NM+HR / mania`）及 `LegacyScoreSimulator` 所需的全部隐式依赖，**已在 3,000 张随机 `mode 0` 谱面上对真实 `g0v0` 转换器验证 0 差异**。详情见 [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md)。
- 附带按 `16B MD5` 排序的二分检索索引（`22 B/map`）。

---

## 快速上手（C# / .NET 10）

```bash
dotnet build -c Release

# 默认 SOAv3/BME2（GroupPcol, Brotli-11, grp=64, exact_f64, 拒绝 Aspire）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out.bme

# 更高压缩率（grp=256, exact_f64 或 snap_1e4）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_g256.bme \
  --format v3 --layout group_pcol --backend brotli --quality 11 --group-size 256
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_s4.bme \
  --format v3 --layout group_pcol --backend brotli --quality 11 --group-size 256 --snap-1e4

# 兼容全跨模式转换（std → taiko / catch / mania），可选 Aspire 回退
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_kc.bme \
  --format v3 --layout group_pcol --backend brotli --quality 11 --group-size 64 --keep-converts --aspire fallback

# 单图独立低延迟（PerMap）或极速 Zstd 后端
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_pm.bme \
  --format v3 --layout per_map --backend brotli --quality 11
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_z15.bme \
  --format v3 --layout group_pcol --backend zstd --quality 15 --group-size 64

# 兼容旧版 SOAv2/BME1（若需 <30 µs 极限单图延迟）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_v2.bme \
  --format v2 --layout per_map

# 全量校验 + 3,000 次随机 MD5 查询压测（自动识别 BME1 / BME2）
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify out.bme --zip path/to/server-074-fixed.zip --queries 3000
```

C# 库调用：

```csharp
using BeatmapEnc;

using var archive = new BmeV2Archive("out.bme"); // 旧版 BME1 使用 BmeArchive
byte[] md5 = Convert.FromHexString("0123456789abcdef0123456789abcdef");

if (archive.TryGetGameplay(md5, out var beatmap))
{
    // 若需喂回 osu.Game LegacyBeatmapDecoder（如跨模式转换）：
    string osuText = OsuParser.ToOsuText(beatmap!);
}
else if (archive.TryGetAspireRaw(md5, out var rawOsu))
{
    // --aspire fallback 模式下的原始字节
}
```

---

## C# Release 端到端实测数据

数据集：`server-074-fixed.zip`（**19,977 张 / 873.81 MiB raw / 218.19 MiB zip**；干净集 **19,892 张 / 827.10 MiB raw / 211.97 MiB zip**；拒绝 **85 张 Aspire**，原始 `46.70 MiB`，回退 `brotli-11` 占 `2.24 MiB` / `zstd-15` 占 `2.85 MiB`）。全部配置均含 `0.417 MiB` MD5 排序索引并通过 **19,892/19,892** 往返校验。

### SOAv3 / BME2（推荐，CABAC + D4-LZ77 + 几何预测）

| 配置 | 落盘体积 (MiB) | 压缩比 (vs clean raw) | Pack | `MD5 → full decode` `p50 / p95` | 跨模式转换 |
|---|---:|---:|---:|---|---|
| `PerMap` `brotli-11`, `exact_f64` | **46.539** | **17.77×** | 6.41 s | **336.8 / 1,256.0 µs** | 不保证 |
| `GroupPcol` `zstd-15` `grp=64`, `exact_f64` | **43.937** | **18.83×** | **4.05 s** | **441.2 / 1,358.0 µs** | 不保证 |
| `GroupPcol` `brotli-11` `grp=64`, `exact_f64` | **43.733** | **18.91×** | 6.84 s | 595.9 / 1,339.7 µs | 不保证 |
| **`GroupPcol` `brotli-11` `grp=256`, `exact_f64`** | **43.186** | **19.15×** | 6.76 s | 1,028.4 / 3,040.1 µs | 不保证 |
| **`GroupPcol` `brotli-11` `grp=256`, `snap_1e4`** | **42.630** | **19.40×** | 6.49 s | 1,192.8 / 3,756.5 µs | 不保证 |
| **`GroupPcol` `brotli-11` `grp=64`, `keep_converts`** | **46.987** | **17.60×** | 5.41 s | 731.7 / 1,868.7 µs | **100% (0/3000)** |
| `GroupPcol` `brotli-11` `grp=256`, `keep_converts` | **46.311** | **17.86×** | 6.78 s | 1,229.8 / 3,655.5 µs | **100% (0/3000)** |
| `GroupPcol` `brotli-11` `grp=64`, `keep_converts`, `+85 aspire` | **49.230** | **16.80×*** | 12.93 s | 711.8 / 1,619.5 µs | **100% (0/3000)** |

*\* 含 `2.24 MiB` Aspire 原始回退（对比总原始 `873.81 MiB` 为 `17.75×`）。*

### SOAv2 / BME1（历史基线，纯 Zstd 无 CABAC）

| 配置 | 落盘体积 (MiB) | 压缩比 (vs clean raw) | Pack | `MD5 → full decode` `p50 / p95` | 跨模式转换 |
|---|---:|---:|---:|---|---|
| `PerMap` `z15+dict`, `exact_f64` | 57.137 | 14.48× | 4.02 s | **27.3 / 88.3 µs** | 不保证 |
| `GroupPcol` `grp=64`, `exact_f64` | 50.393 | 16.41× | 2.59 s | 453.3 / 957.4 µs | 不保证 |
| `GroupPcol` `grp=64`, `snap_1e4` | 49.027 | 16.87× | 2.43 s | 391.1 / 774.6 µs | 不保证 |
| `GroupPcol` `grp=64`, `keep_converts` | 54.384 | 15.21× | 2.64 s | 462.4 / 801.5 µs | **100% (0/3000)** |

*作为对比，字节级无损基线中 `zip (deflate-4)` 为 **218.19 MiB**（`4.00×`），`raw zstd-15+dict` 为 **167.09 MiB**（`5.23×`），全库 `solid lf zstd-19` 为 **147.87 MiB**（`5.91×`）。*

- **`--keep-converts` 净成本（SOAv3）**：`GroupPcol grp=64` 上仅 **`+3.25 MiB`（`+7.4%`）**，`grp=256` 仅 **`+3.13 MiB`**。
- **真实 `g0v0` 转换器对齐测试**（3,000 张随机 `mode 0` 谱面，直接从 `BME2` 归档解出验证）：
  - `TaikoBeatmapConverter`: **0/3000 差异**
  - `CatchBeatmapConverter + CatchBeatmapProcessor (NM)`: **0/3000 差异**
  - `CatchBeatmapConverter + CatchBeatmapProcessor (HR)`: **0/3000 差异**
  - `ManiaBeatmapConverter`: **0/3000 差异**

完整实验明细（消融、分列熵、16–256 张分组对比、神经网络 `CompactCFGRU` + 算术编码混合探针）见 [benchmarks/summary.md](benchmarks/summary.md) 与 [benchmarks/results.json](benchmarks/results.json)。

---

## 目录结构

```text
beatmap_enc/
├── BeatmapEnc.slnx
├── src/
│   ├── BeatmapEnc/                # 核心 C# 类库（仅依赖 ZstdSharp.Port）
│   │   ├── Beatmap.cs
│   │   ├── OsuParser.cs           # .osu 解析、Aspire 过滤、keep_converts TP 裁剪、ToOsuText()
│   │   ├── BitPrimitives.cs       # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── RangeCoder.cs          # 32-bit 二进制区间编码器与 PAQ 逻辑混合查找表
│   │   ├── SoaV3Codec.cs          # SOAv3 四模式编解码（CABAC + D4-LZ77 + 滑条几何预测）
│   │   ├── BmeV2Container.cs      # BME2 单文件容器（Brotli-11 / Zstd + 静态先验表 + MD5 索引）
│   │   ├── SoaV2Codec.cs          # SOAv2 历史兼容编解码与 Verify() 校验器
│   │   └── BmeContainer.cs        # BME1 历史兼容容器
│   └── BeatmapEnc.Cli/
│       └── Program.cs             # pack / verify CLI（自动识别 BME1 / BME2）
├── docs/
│   └── CONVERSION_DEPENDENCIES.md # Taiko / Catch / Mania 转换隐式依赖逐行源码分析
├── benchmarks/
│   ├── summary.md
│   └── results.json
├── research/                      # 研究用 Python 实验脚本（基线、分模式探针、神经混合）
│   ├── bench_baseline.py
│   ├── probe_modes123.py
│   └── neural_hybrid_probe.py
└── README.md
```

---

## 选型建议

- **极致压缩比（纯经典 C#、零 ML 权重、全量精确 `f64`）**：`SOAv3 GroupPcol brotli-11 grp=256`（**43.19 MiB**，`19.15×`，`p50 = 1.03 ms`）；允许 `<1e-4 px` 滑条长度误差可降至 **42.63 MiB**（`19.40×`）。
- **压缩比与延迟均衡**：`SOAv3 GroupPcol zstd-15 grp=64`（**43.94 MiB**，`18.83×`，`p50 = 441 µs`，打包仅 `4.05 s`）或 `brotli-11 grp=64`（**43.73 MiB**，`p50 = 596 µs`）。
- **单图完全独立、O(1) 增量写入**：`SOAv3 PerMap brotli-11`（**46.54 MiB**，`17.77×`，`p50 = 337 µs`）；若只需 `< 30 µs` 极限微秒级延迟可选 `SOAv2 PerMap z15+dict`（`57.14 MiB`，`p50 = 27.3 µs`）。
- **需兼容 `std → taiko / catch / mania` 跨模式转换**：`SOAv3 GroupPcol brotli-11 grp=64 --keep-converts`（**46.99 MiB**，`17.60×`，`p50 = 732 µs`）或 `grp=256`（**46.31 MiB**，`17.86×`）。
- **神经网络冷归档边界**：在 RTX 5060 上验证的粗细因子分解 `CompactCFGRU(d128, L2)`（仅 `0.24 MiB` int8 权重）可将 `std (x, y)` 压至 `14.000 b/obj`（净 `19.09 MiB`），`d256, L2`（`0.78 MiB` 权重）可达 `13.709 b/obj`（数据 `18.46 MiB`），在纯经典 `SOAv3` 基础上预计仅余约 `0.4–1.0 MiB` 净空间。
