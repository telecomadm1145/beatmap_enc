# beatmap_enc

[English](README.md) | **简体中文**

针对 osu! 谱面（`.osu`）的**玩法等价列式 + CABAC 几何压缩格式（SOAv3 / SOAv2）与 SHA-256 检索容器（BME3）**，以 **C# / .NET 10** 作为参考实现（唯一外部依赖：`ZstdSharp.Port`；`Brotli-11` 使用 .NET 10 原生 `System.IO.Compression.BrotliEncoder`）。

- 丢弃非玩法内容（Storyboard、编辑器配置、配色、元数据、无操作绿线 TimingPoints、原生模式下冗余音效串）。
- 拒绝 Aspire/异常谱面（也支持 `--aspire fallback` 回退存储原始 `.osu`）。
- 利用 `std / taiko / catch / mania` 各自真实解码规则压缩（对照 `g0v0` / osu!lazer `BeatmapConverter`）。
- **SOAv3 压缩优化**（较 SOAv2 再降 **13–19%**，零神经网络权重、全量无损）：
  - **Mode 0 统一 32-bit 二进制区间编码（CABAC）**：含 11 KiB 语料静态先验表 + 每图惰性初始化 PAQ 逻辑混合、多物件 D4 翻转 LZ77 序列续接、真实 `P(2)`/`L(1)` 滑条尾与出口切向量追踪、11 档圆壳 `Y | X, R_est` 预测与屏幕边界截断、同图 `D4-256` 规范化滑条形状 LRU 缓存、`L(1)` 八分圆壳预测、`P(2)` 弦优先 + Paeth 三切变精确整数旋转圆弧矢高预测、`B` 红锚点速度重置，以及自适应节拍时间流与滑条重复/长度标签统一编码。
  - **独立 per-map CABAC 切片**：`std_cabac` 存为原始熵编码流，在 `GroupPcol` 中对任意单图均 `O(1)` 切片直读，无需解压同组其余谱面的空间数据。
  - **TimingPoints 红绿分拆**：顺序完全保真，绿线对齐红线 `D=4` 节拍网格 + `16-LRU` 精确 `BeatLength` 缓存。
  - **精确 `f64` 滑条长度**：`32-LRU`（命中率 91.8%）+ 精确 `f64`/`f32` 节拍对齐。
  - **Mania 专项优化**：按 `(KeyCount, SetID, BeatmapID)` 分组 + `m_hbits` 子集位编码（仅对活跃轨输出 1 bit）。
  - **后端支持**：默认 .NET 10 原生 `Brotli-11`，也支持 `--backend zstd`（极速低延迟）。
- 支持 **`--keep-converts`**：精确保留跨模式转换（`mode 0 → taiko / catch NM+HR / mania`）及 `LegacyScoreSimulator` 所需的全部隐式依赖，**已在 3,000 张随机 `mode 0` 谱面上对真实 `g0v0` 转换器验证 0 差异**。详情见 [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md)。
- **正确性保障与低内存流式打包**：默认保留 Std `Breaks`、保留原生 Taiko 大连打鼓（`Finish = 4`）、对齐 lazer 坐标截断与老图解析、对 Mania 重复同刻同列音符与浮点时间戳防呆回退；内置 **135,919 张 Ranked 全集（34.53 亿决策）预校准先验表（`12.84 KiB` 嵌入式资源）**，支持 `--prior pretrained|train` 与无状态单图编解码 `BmeV2Archive.EncodeSingleMap` / `DecodeSingleMap`；`BME2` 采用两遍流式编码（`BmeV2Archive.WriteFromZip`）+ 多核流式校验，**202,153 张 / 5.17 GiB Ranked 全集打包峰值内存仅 ~456–767 MiB**。
- 附带按 `32B SHA-256` 排序的二分检索索引（`38 B/map`）。

---

## BME3 版本迁移

默认打包使用原始 .osu 字节的 SHA-256，包含 BOM、行尾和末尾换行。CLI 查找、删除需要 64 位十六进制字符串。玩法索引为每张 38 字节，原文回退索引为 44 字节，均比 BME2 增加 16 字节。下方早期基准沿用 BME2 或 BME1 数据。

BmeV2Archive 仍可按旧 MD5 读取 BME2。新 BeatmapStore 只接受 BME3 分片、版本 2 的 manifest 和 BMW2 日志。请保留旧目录，用原始 ZIP 重新 pack、verify，再向全新目录执行 store init 和 store put。迁移时按业务记录恢复仍有效的版本与删除状态。结构化谱面只保留玩法数据，不能对 ToOsuText 的输出求哈希来补原始文件的 SHA-256。原文、业务版本与兼容 MD5 映射应另行保管。

## 快速上手（C# / .NET 10）

```bash
dotnet build -c Release

# 默认 SOAv3/BME3（GroupPcol, Brotli-11, grp=64, exact_f64, 拒绝 Aspire）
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

# 全量校验 + 3,000 次随机索引查询压测（自动识别 BME1 / BME2 / BME3）
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify out.bme --zip path/to/server-074-fixed.zip --queries 3000

# LSM 分层存储引擎（L1 只读 BME3 基础包 + L0 可写 CRC32 WAL + 合并）
dotnet run --project src/BeatmapEnc.Cli -c Release -- store init ./my_store --base ranked_202k.bme --backend zstd --quality 15
dotnet run --project src/BeatmapEnc.Cli -c Release -- store put ./my_store new_maps.zip   # 或单张 .osu / 文件夹
dotnet run --project src/BeatmapEnc.Cli -c Release -- store get ./my_store <sha256_hex> [--out restored.osu]
dotnet run --project src/BeatmapEnc.Cli -c Release -- store delete ./my_store <sha256_hex>
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store           # Minor: WAL → 新 L1 分片
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store --major   # Major: 全分片+WAL 合并并物理回收墓碑
dotnet run --project src/BeatmapEnc.Cli -c Release -- store status ./my_store
dotnet run --project src/BeatmapEnc.Cli -c Release -- store bench ./my_store --queries 5000
```

C# 库调用：

```csharp
using BeatmapEnc;

// 1) 单文件只读归档
using var archive = new BmeV2Archive("out.bme");
byte[] sha256 = System.Security.Cryptography.SHA256.HashData(rawOsuBytes);
if (archive.TryGetGameplay(sha256, out var beatmap))
{
    string osuText = OsuParser.ToOsuText(beatmap!);
}

// 2) 无状态单图压缩（内置 Ranked 预校准先验，适合 DB BYTEA / Redis / KV）
byte[] blob = BmeV2Archive.EncodeSingleMap(parsedBm, BmeBackend.Zstd, quality: 15);
DecodedBeatmap decoded = BmeV2Archive.DecodeSingleMap(blob);

// 3) LSM 分层读写引擎（L0 CRC32 WAL + L1 BME3 分片）
using var store = BeatmapStore.OpenOrCreate("./my_store");
store.Put(rawOsuBytes, beatmapId);
if (store.TryGetGameplay(sha256, out var bm)) { /* 毫秒内直出 */ }
store.FlushWalToShard(); // Minor Compaction
```

---

## C# Release 端到端实测数据

数据集：`server-074-fixed.zip`（**19,977 张 / 873.81 MiB raw / 218.19 MiB zip**；干净集 **19,892 张 / 827.10 MiB raw / 211.97 MiB zip**；拒绝 **85 张 Aspire**，原始 `46.70 MiB`，回退 `brotli-11` 占 `2.24 MiB` / `zstd-15` 占 `2.85 MiB`）。全部配置均含 `0.417 MiB` MD5 排序索引并通过 **19,892/19,892** 往返校验。

### SOAv3 / BME2（历史数据，CABAC + D4-LZ77 + 几何预测）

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

* \* 含 `2.24 MiB` Aspire 原始回退（对比总原始 `873.81 MiB` 为 `17.75×`）。修复 4 项审查缺陷并改用流式打包后，同期全量含回退（`19,913` 洁净 + `64` 回退）为默认 **`45.897 MiB`**（`19.04×`）/ `--keep-converts` **`49.069 MiB`**（`17.81×`），峰值内存 `<480 MiB`。*

### 24 年前 Ranked 全集（`ranked.zip`：202,153 张 / 5,295.52 MiB raw / 1,443.29 MiB ZIP）

全部配置启用 `--aspire fallback` 完整覆盖全部 **202,153 张**谱面（`202,072` 洁净 + 仅 `81` 张回退 = `0.040%`；`119,003,984` HitObjects），含 `4.24 MiB` MD5 索引。

| 配置（SOAv3 / BME2 流式打包） | 落盘体积 (MiB) | 压缩比 (vs 5.17 GiB raw) | 相对 ZIP | Pack (P1+P2) | 峰值内存 | `MD5 → full decode` (10k) `p50 / p99` | 全量校验 |
|---|---:|---:|---:|---:|---:|---|---|
| `PerMap` `brotli-11`, `exact_f64` | **309.835** | **17.09×** | 4.66× | 161.5 s | **456.5 MiB** | **220.2 / 1,332.1 µs** | — |
| `GroupPcol` `zstd-15` `grp=64`, `exact_f64` | **284.325** | **18.63×** | 5.08× | **142.9 s** | 688.0 MiB | **299.3 / 1,839.6 µs** | **202,072+81 (0 px)** |
| `GroupPcol` `brotli-11` `grp=64`, `exact_f64` | **281.923** | **18.78×** | 5.12× | 190.4 s | 766.7 MiB | 476.0 / 1,914.2 µs | **202,072+81 (0 px)** |
| **`GroupPcol` `brotli-11` `grp=256`, `exact_f64`** | **276.924** | **19.12×** | **5.21×** | 158.4 s | 705.4 MiB | 901.1 / 5,074.1 µs | — |
| **`GroupPcol` `brotli-11` `grp=64`, `keep_converts`** | **302.202** | **17.52×** | 4.78× | 174.9 s | 760.6 MiB | 572.5 / 2,437.5 µs | **202,072+81 (0 px)** |

### LSM 分层存储引擎实测（202k Ranked L1 基础包 + 19,977 `server-074` 实时增量）

- **挂载 202,153 张 Ranked L1 基础包（`281.92 MiB`）**：`store init --base` 耗时 **`0.90 s`**（零重编码）。
- **实时增量写入 `server-074`**：自动去重 8 张重叠图，将 **19,969 张新图**（`19,905` 玩法 + `64` Aspire）实时写入 L0 `delta.wal` 仅耗时 **`14.94 s`（`1,337 张/秒`）**，WAL 占 **`49.45 MiB`**（写入即达 `17.67×`）。
- **L0 + L1 混合查询（222,122 张）**：冷启动含 WAL CRC32 回放 `0.276 s`，5,000 次随机查表 **`p50 = 434.9 µs`**（`p99 = 1,595 µs`）。
- **Minor Compaction（WAL → `shard_000002.bme`）**：耗时 **`6.38 s`（`3,128 张/秒`）**，增量包再缩至 **`46.63 MiB`**；合并后全库 **222,122 张（约 6.02 GiB 原始）总占 `328.56 MiB`（`18.77×`）**，启动 `0.160 s`，随机查表 **`p50 = 424.3 µs`**。
- **故障与一致性压测**：通过 WAL 断电截尾恢复、L1 墓碑跨 Minor Compaction 防复活、6 线程并发读写、Major Compaction 全量合并与墓碑物理回收及 100% 往返校验。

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
│   │   ├── Data/ranked_prior_v3.br # 135,919 张 Ranked 全集预校准先验表（12.84 KiB 嵌入式资源）
│   │   ├── Beatmap.cs
│   │   ├── OsuParser.cs           # .osu 解析、Aspire 过滤、keep_converts TP 裁剪、ToOsuText()
│   │   ├── BitPrimitives.cs       # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── RangeCoder.cs          # 32-bit 二进制区间编码器与 PAQ 逻辑混合查找表
│   │   ├── SoaV3Codec.cs          # SOAv3 四模式编解码（CABAC + D4-LZ77 + 滑条几何预测）
│   │   ├── BmeV2Container.cs      # BME3/BME2 单文件容器、流式打包与无状态单图编解码
│   │   ├── BeatmapStore.cs        # LSM 分层存储引擎（L0 CRC32 WAL + L1 BME3 分片 + 大小合并）
│   │   ├── SoaV2Codec.cs          # SOAv2 历史兼容编解码与 Verify() 校验器
│   │   └── BmeContainer.cs        # BME1 历史兼容容器
│   └── BeatmapEnc.Cli/
│       └── Program.cs             # pack / verify / store CLI（自动识别 BME1 / BME2 / BME3）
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
