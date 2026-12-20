# beatmap_enc

针对 osu! 谱面（`.osu`）的**玩法等价列式压缩格式（SOAv2）与 MD5 检索容器（BME1）**，以 **C# / .NET 10** 作为参考实现（唯一外部依赖：`ZstdSharp.Port`）。

- 丢弃非玩法内容（Storyboard、编辑器配置、配色、元数据、无操作绿线 TimingPoints、原生模式下冗余音效串）。
- 拒绝 Aspire/异常谱面（也支持 `--aspire fallback` 将原始 `.osu` 用 `zstd-15` 回退存储）。
- 利用 `std / taiko / catch / mania` 各自真实解码规则压缩（对照 `g0v0` / osu!lazer `BeatmapConverter`）。
- 支持 **`--keep-converts`**：精确保留跨模式转换（`mode 0 → taiko / catch NM+HR / mania`）及 `LegacyScoreSimulator` 所需的全部隐式依赖，**已在 3,000 张随机 `mode 0` 谱面上对真实 `g0v0` 转换器验证 0 差异**。详情见 [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md)。
- 附带按 `16B MD5` 排序的二分检索索引（`22 B/map`）。

---

## 快速上手（C# / .NET 10）

```bash
dotnet build -c Release

# 默认核心模式（grp=64, 6-fam, exact_f64, 拒绝 Aspire）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out.bme

# 兼容全跨模式转换（std → taiko / catch / mania），带 Aspire 回退
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_kc.bme \
  --layout group_pcol --group-size 64 --keep-converts --aspire fallback

# 极致压缩（snap_1e4, <1e-4 px）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack path/to/server-074-fixed.zip out_s4.bme \
  --layout group_pcol --group-size 64 --snap-1e4 --aspire reject

# 全量校验 + 3,000 次随机 MD5 查询压测
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify out.bme --zip path/to/server-074-fixed.zip --queries 3000
```

C# 库调用：

```csharp
using BeatmapEnc;

using var archive = new BmeArchive("out.bme");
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

数据集：`server-074-fixed.zip`（**19,977 张 / 873.81 MiB raw / 218.19 MiB zip**；干净集 **19,892 张 / 827.10 MiB raw / 211.97 MiB zip**；拒绝 **85 张 Aspire**，原始 `46.70 MiB`，回退 `zstd-15` 占 `2.85 MiB`）。全部配置均含 `0.417 MiB` MD5 排序索引并通过 **19,892/19,892** 往返校验。

| 配置 | 落盘体积 (MiB) | 压缩比 (vs clean raw) | Pack | `MD5 → cols` `p50 / p95` | `MD5 → full decode` `p50 / p95` | 跨模式转换 |
|---|---:|---:|---:|---|---|---|
| `PerMap` `z15+dict`, `exact_f64` | 57.137 | 14.48× | 4.02 s | **9.6 / 24.4 µs** | **27.3 / 88.3 µs** | 不保证 |
| `PerMap` `z15+dict`, `keep_converts` | 62.117 | 13.32× | 5.26 s | **11.6 / 27.8 µs** | **33.2 / 98.2 µs** | **100% (0/3000)** |
| `Group6Fam` `grp=64`, `exact_f64` | 50.842 | 16.27× | 3.05 s | 477.5 / 880.3 µs | 506.4 / 930.1 µs | 不保证 |
| `GroupPcol` `grp=64`, `exact_f64` | 50.393 | 16.41× | 2.59 s | 425.3 / 884.9 µs | 453.3 / 957.4 µs | 不保证 |
| `GroupPcol` `grp=64`, `snap_1e4` | **49.027** | **16.87×** | **2.43 s** | 365.9 / 727.9 µs | 391.1 / 774.6 µs | 不保证 |
| **`GroupPcol` `grp=64`, `keep_converts`** | **54.384** | **15.21×** | **2.64 s** | 434.6 / 752.9 µs | 462.4 / 801.5 µs | **100% (0/3000)** |
| `Group6Fam` `grp=64`, `keep_converts`, `+85 aspire` | 57.778 | 14.32×* | 3.44 s | 503.7 / 954.0 µs | 532.0 / 1,017.5 µs | **100% (0/3000)** |

*\* 含 `2.85 MiB` Aspire 原始回退。作为对比，字节级基线中 `raw zstd-15+dict` 为 **167.09 MiB**（`5.23×`），`setgrp 256K zstd-15` 为 **161.31 MiB**（`5.42×`），全库 `solid lf zstd-19` 为 **147.87 MiB**（`5.91×`）。*

- **`--keep-converts` 净成本**：`GroupPcol grp=64` 上仅 **`+3.99 MiB`（`+7.9%`）**、解码仅多 **`+9 µs`**。
- **真实 `g0v0` 转换器对齐测试**（3,000 张随机 `mode 0` 谱面）：
  - `TaikoBeatmapConverter`: **0/3000 差异**
  - `CatchBeatmapConverter + CatchBeatmapProcessor (NM)`: **0/3000 差异**
  - `CatchBeatmapConverter + CatchBeatmapProcessor (HR)`: **0/3000 差异**
  - `ManiaBeatmapConverter`: **0/3000 差异**

完整实验明细（消融、分列熵、16–256 张分组对比、神经网络 + 算术编码混合探针）见 [benchmarks/summary.md](benchmarks/summary.md) 与 [benchmarks/results.json](benchmarks/results.json)。

---

## 目录结构

```text
beatmap_enc/
├── BeatmapEnc.sln
├── src/
│   ├── BeatmapEnc/                # 核心 C# 类库（仅依赖 ZstdSharp.Port）
│   │   ├── Beatmap.cs
│   │   ├── OsuParser.cs           # .osu 解析、Aspire 过滤、keep_converts TP 裁剪、ToOsuText()
│   │   ├── BitPrimitives.cs       # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── SoaV2Codec.cs          # SOAv2 四模式编解码与校验
│   │   └── BmeContainer.cs        # BME1 单文件容器与排序 MD5 索引读写
│   └── BeatmapEnc.Cli/
│       └── Program.cs             # pack / verify CLI
├── docs/
│   └── CONVERSION_DEPENDENCIES.md # Taiko / Catch / Mania 转换隐式依赖逐行源码分析
├── benchmarks/
│   ├── summary.md
│   └── results.json
├── research/                      # 历史研究用 Python 实验脚本（基线、分模式探针、神经混合）
│   ├── bench_baseline.py
│   ├── probe_modes123.py
│   └── neural_hybrid_probe.py
└── README.md
```

---

## 选型建议

- **只要原生模式、追求最低延迟（< 30 µs）与 O(1) 增量写入**：`PerMap z15+dict`（**57.14 MiB**，`p50 = 27.3 µs`）。
- **只要原生模式、追求最小体积**：`GroupPcol grp=64 snap_1e4`（**49.03 MiB**，`16.87×`，`p50 = 391 µs`）或 `exact_f64`（**50.39 MiB**，`16.41×`）。
- **需要同时支持 `std → taiko / catch / mania` 跨模式转换**：**`GroupPcol grp=64 --keep-converts`**（**54.38 MiB**，`15.21×`，`p50 = 462 µs`）或 `PerMap --keep-converts`（**62.12 MiB**，`p50 = 33.2 µs`）。
- **冷归档极限**：参考 `research/neural_hybrid_probe.py` 叠加 `HybridGRU` + `AnchorMLP` + rANS/AC 可在干净核心模式上再净省 ~`3.1 MiB`。
