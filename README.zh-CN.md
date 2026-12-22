<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/wordmark-dark.zh-CN.svg" />
    <source media="(prefers-color-scheme: light)" srcset="assets/wordmark-light.zh-CN.svg" />
    <img src="assets/wordmark-light.zh-CN.svg" width="100%" alt="beatmap_enc — 基于 .NET 10 的 osu! 谱面与回放编解码库" />
  </picture>
</h1>

<div align="center">

[English](README.md) · **简体中文**　 | 　[实测对比](#实测对比) · [核心能力](#核心能力) · [快速上手](#快速上手) · [选型建议](#选型建议) · [离线二维码](#离线二维码谱面) · [开发与验证](#开发与验证)

</div>

**beatmap_enc** 是纯托管 C#（.NET 10）实现的 osu! 谱面与回放编解码及存储库（仅依赖 `ZstdSharp.Port`）。保留 osu! 四模式完整玩法语义，逐位无损压缩回放帧，按原始字节 SHA-256 检索并支持 LSM 可读写分层存储，[x64 与 ARM64 编码输出逐字节一致](benchmarks/e2e.md)。

## 实测对比

<picture>
  <source media="(max-width: 640px) and (prefers-color-scheme: dark)" srcset="assets/overview-compact-dark.zh-CN.svg" />
  <source media="(max-width: 640px)" srcset="assets/overview-compact-light.zh-CN.svg" />
  <source media="(prefers-color-scheme: dark)" srcset="assets/overview-dark.zh-CN.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/overview-light.zh-CN.svg" />
  <img src="assets/overview-light.zh-CN.svg" width="100%" alt="Ranked 谱面库比 ZIP 小 80.6%，RPF9 比原始 .osr 帧流小 68.1%。RPF9 每秒编码 320,833 帧、解码 690,075 帧。" />
</picture>

- **整库归档（`BME3`）**　将 202,153 张 Ranked `.osu` 谱面（原文 `5,295.52 MiB`，ZIP `1,443.29 MiB`）压至 **`279.98 MiB`**（含 32 字节 SHA-256 索引），相对原文压缩比 **`18.91×`**，比 ZIP **节省 80.6%**。
- **回放帧流（`RPF9`）**　将 40 条标准 `.osr` 回放帧流（`332,143` 帧）无损压至 **`12.33 bit/帧`**（比 `.osr` LZMA 帧流 **小 68.1%**）；编码吞吐为 `.osr` 的 **`2.09 倍`**（`32.08 万` vs `15.32 万`帧/秒），读取原始 `.osr` 帧流的解码吞吐为 RPF9 的 **`2.58 倍`**（`177.93 万` vs `69.01 万`帧/秒），全部帧与随机种子逐位一致。

<picture>
  <source media="(max-width: 640px) and (prefers-color-scheme: dark)" srcset="assets/scoreboard-compact-dark.zh-CN.svg" />
  <source media="(max-width: 640px)" srcset="assets/scoreboard-compact-light.zh-CN.svg" />
  <source media="(prefers-color-scheme: dark)" srcset="assets/scoreboard-dark.zh-CN.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/scoreboard-light.zh-CN.svg" />
  <img src="assets/scoreboard-light.zh-CN.svg" width="100%" alt="beatmap_enc 整体实测跑分总表：涵盖 202k Ranked BME3 归档、LSM 分层存储、500 张单图五方案对照与 RPF9 无损回放。" />
</picture>

<details>
<summary>整体实测跑分明细表 · 可复制原始数值、测试基线与保真口径</summary>

测试平台：Windows x64（Intel Core Ultra 7 255HX，`.NET 10.0.12` Release，单条对照与回放压测关闭分层编译；`x64` AVX-VNNI/AVX2/标量与 `ARM64` NEON/标量五条路径 `50/50` 输出逐字节一致）：

| 类别 | 方案与配置 | 测试集与基线 | 输出体积 / 密度 | 压缩比 / 相对收益 | 编码 / 写入速度 | 解码 / 随机查询 | 保真与校验范围 |
|---|---|---|---:|---:|---:|---:|---|
| **整库归档** | **`BME3` 极致密度**<br /><sub>`GroupPcol` · `brotli-11` · `grp=256`</sub> | `202,153` 张 Ranked<br /><sub>原文 `5,295.52 MiB` · ZIP `1,443.29 MiB`</sub> | **`279.98 MiB`**<br /><sub>`1,452 B/张`</sub> | **`18.91×`**<br /><sub>比 ZIP **小 80.6%**</sub> | `79.1 s`<br /><sub>`2,557 张/秒`</sub> | 全量校验 `43.3 s`<br /><sub>`4,669 张/秒`</sub> | 四模式玩法（`0 px` 误差）+ `81` 张原文回退 |
| **整库归档** | **`BME3` 生产转换归档**<br /><sub>`GroupPcol` · `zstd-15` · `grp=64` · `--keep-converts`</sub> | `202,153` 张 Ranked<br /><sub>原文 `5,295.52 MiB` · 峰值内存 `610.3 MiB`</sub> | **`307.73 MiB`**<br /><sub>`1,596 B/张`</sub> | **`17.21×`**<br /><sub>比 ZIP **小 78.7%**</sub> | `151.6 s`<br /><sub>`1,334 张/秒`</sub> | **`p50 = 325 µs`**<br /><sub>`p95 = 957 µs`</sub> | **0 / 3,000** 转换差异 + `81` 张原文回退 |
| **整库归档** | **`BME3` 高密度转换归档**<br /><sub>`GroupPcol` · `brotli-11` · `grp=64` · `--keep-converts`</sub> | `19,977` 张 `server-074`<br /><sub>原文 `873.81 MiB` · ZIP `218.19 MiB`</sub> | **`49.42 MiB`**<br /><sub>`2,594 B/张`</sub> | **`17.68×`**<br /><sub>比 ZIP **小 77.4%**</sub> | `32.5 s`<br /><sub>`615 张/秒`</sub> | `p50 = 728 µs`<br /><sub>`p95 = 2,009 µs`</sub> | 完整跨模式转换（`0 px` 误差）+ `64` 张原文回退 |
| **分层存储** | **`BeatmapStore` 在线读写**<br /><sub>`L1 BME3 ×2` + `L0 BMW2` · `zstd-15` · `KeepConverts`</sub> | `222,122` 个不同 SHA-256<br /><sub>约 `6.02 GiB` 原文（`Ranked + 074`）</sub> | **`357.93 MiB`**<br /><sub>冷启动 `0.180 s`</sub> | **`17.23×`**<br /><sub>Minor 合并 `2,399 张/秒`</sub> | WAL `1,210 张/秒`<br /><sub>挂载基础包 `0.99 s`</sub> | **`p50 = 342 µs`**<br /><sub>`p95 = 925 µs`</sub> | CRC-32 截尾恢复 + 墓碑回收 |
| **单图直编** | **`EncodeSingleMap` (`SOAv3`)**<br /><sub>`0 B` 先验头 · `zstd-15` · `keepConverts`</sub> | `500` 张标准图（`372,672` 物件）<br /><sub>原文 `19,914,688 B`（`18.99 MiB`）</sub> | **`1.50 MiB`**<br /><sub>`3.06 KiB/张`</sub> | **`12.70×`**<br /><sub>比 XZ **小 65.5%**</sub> | **`1,032 张/秒`** | `2,131 张/秒` | 玩法 + 全跨模式转换（`0 px` 误差） |
| **单图直编** | `XZ / LZMA2`（`preset 6`） | 同批 `500` 张标准图 | `4.34 MiB`<br /><sub>`8.88 KiB/张`</sub> | `4.38×`<br /><sub>`1.00×` XZ 基线</sub> | `114 张/秒` | `1,331 张/秒`<br /><sub>含 `OsuParser`</sub> | 原始 `.osu` 全字节无损 |
| **单图直编** | `Zstd 15` / `Brotli 6` / `DEFLATE` | 同批 `500` 张标准图 | `4.72 / 4.95 / 5.35 MiB` | `4.02× / 3.84× / 3.55×` | `252 / 765 / 2,570 张/秒` | `2,383 / 2,072 / 2,289 张/秒` | 原始 `.osu` 全字节无损 |
| **无损回放** | **`ReplayCodec` (`RPF9 h64`)**<br /><sub>内置 `27.1 KiB` GRU + `PAQ-v3` + FFT</sub> | `40` 条标准回放（`332,143` 帧）<br /><sub>`.osr` `1,566.3 KiB` · 二进制 `6.34 MiB`</sub> | **`499.8 KiB`**<br /><sub>**`12.33 bit/帧`**</sub> | **`12.98×`**（对比二进制）<br /><sub>比 `.osr` **小 68.1%**</sub> | **`320,833 帧/秒`**<br /><sub>`.osr` 的 `2.09×`</sub> | `690,075 帧/秒`<br /><sub>（三轮组 `77.0 万`）</sub> | **100% `BitEquals`**（含种子，双架构一致） |
| **无损回放** | `.osr` 原件 / 重新编码<br /><sub>差分时间 ASCII + LZMA（`2 MiB` 字典）</sub> | 同批 `40` 条标准回放（六轮成对交替） | `1,566.3 KiB`<br /><sub>`38.63 bit/帧`</sub> | `4.14×`（对比二进制）<br /><sub>`1.00×` `.osr` 基线</sub> | `153,226 帧/秒` | **`177.9 万`** 原件<br /><sub>**`184.1 万`** 重编</sub> | **100% `BitEquals`**（保留原始随机种子） |
| **无损回放** | `XZ 6` / `Zstd 15` / `Brotli 6` / `DEFLATE` | 同批 `40` 条标准回放（`6,643,060 B` 二进制帧） | `1,829–2,627 KiB`<br /><sub>`45.1–64.8 bit/帧`</sub> | `3.55× / 2.65× / 2.77× / 2.47×` | `22.9万 / 53.5万 / 190万 / 352万` | `579万 / 3376万 / 1590万 / 2464万` | **100% `BitEquals`** |
| **无损回放** | **`RPF9` 扩展语料 & 触屏（TD）**<br /><sub>外挂 `h256`（`617 KiB`）· TD `GLF32-v2`</sub> | `160` 条标准（`151 万`帧）+ `29` 条 TD（`42.7 万`帧）<br /><sub>`.osr` `39.46` / `50.87 bit/帧`</sub> | **`12.49` / `28.27 b/f`**<br /><sub>（`h64`: `12.95 b/f`）</sub> | **`3.16×` / `1.80×`**（对比 `.osr`）<br /><sub>**−68.3%** / **−44.4%**</sub> | `h256` `3.0 万/秒`<br /><sub>TD `8.2 万/秒`</sub> | `h256` `4.6 万/秒`<br /><sub>TD **`112 万/秒`**</sub> | **100% `BitEquals`** |

</details>

<details>
<summary>Ranked 谱面库 · 归档体积与全量校验</summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/archive-dark.zh-CN.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/archive-light.zh-CN.svg" />
  <img src="assets/archive-light.zh-CN.svg" width="100%" alt="202,153 张 Ranked 谱面归档体积对比：原始 .osu 5,295.52 MiB、ZIP 1,443.29 MiB、BME3 279.98 MiB（18.91×，比 ZIP 小 80.6%）。" />
</picture>

样本为 2024 年前的 Ranked 谱面，原始 `.osu` 文件共 `5,295.52 MiB`（不含音频与背景）。`BME3`（`GroupPcol`、`brotli-11`、`grp=256`、内置先验）按玩法语义保存了 `202,072` 张谱面，滑条长度最大误差 `0 px`；其余 `81` 张（`0.040%`）极端/Aspire 谱面通过 `--aspire fallback` 按原文无损回退。该极致密度运行未启用跨模式转换保真（开启 `--keep-converts`、采用 `zstd-15` `grp=64` 时整库为 `307.73 MiB` / `17.21×`）。

[打包配置与校验结果](benchmarks/e2e.md#bme3-ranked)

</details>

<details>
<summary>回放帧流 · .osr 原件、重新编码与 RPF9</summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/osr-dark.zh-CN.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/osr-light.zh-CN.svg" />
  <img src="assets/osr-light.zh-CN.svg" width="100%" alt="40 条标准回放（332,143 帧）：RPF9 12.33 bit/帧 vs .osr 38.63 bit/帧，编码 32.08 万帧/秒，解码 69.01 万帧/秒。" />
</picture>

| 帧流 | 体积（字节） | bit/帧 ↓ | 编码（帧/秒）↑ | 解码（帧/秒）↑ |
|---|---:|---:|---:|---:|
| RPF9 · `h64` | **511,824** | **12.33** | **320,833** | 690,075 |
| `.osr` 原件 | 1,603,934 | 38.63 | — | 1,779,254 |
| `.osr` 重新编码 | 1,603,932 | 38.63 | 153,226 | **1,840,846** |

在 Windows x64 上单线程测试 40 条回放（`332,143` 帧），交替运行六轮取整批耗时中位数。`.osr` 路径计入差分时间文本格式化/解析与 LZMA 编解码（`SharpCompress 0.50.4`），并保留原始种子。计时不含磁盘读写；体积不含 `.osr` 头尾成绩元数据与 RPF9 共享的 `27.1 KiB` 内置模型。

[六轮结果与复测方法](benchmarks/Osr/README.md)

</details>

<details>
<summary>五种方案对比 · beatmap_enc、DEFLATE、Brotli、Zstd 和 XZ</summary>

这组独立测试逐条编解码（不使用多图固实分组），正逆序交替运行三轮。与 `XZ / LZMA2` 相比，`beatmap_enc` 的**单图体积小 65.5%**，**回放帧流小 72.7%**。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks-dark.zh-CN.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/benchmarks-light.zh-CN.svg" />
  <img src="assets/benchmarks-light.zh-CN.svg" alt="五种方案的压缩比与解码速度对比，beatmap_enc 谱面压缩比 12.70 倍，回放压缩比 12.98 倍。" width="100%" />
</picture>

- **500 张标准谱面**（原文 `19.91 MiB`）：`EncodeSingleMap`（`zstd-15`、`keepConverts: true`）平均每张 `3.06 KiB`（**`12.70×`**），保留玩法与跨模式转换数据，每秒编码 `1,032` 张、解码 `2,131` 张。通用方案保留完整 `.osu` 原文，其解码耗时包含 `OsuParser.Parse` 文本解析。
- **同批 40 条回放**（以含模式与种子的预打包二进制帧 `6,643,060 B` 为基准）：`RPF9` 压缩比 **`12.98×`**，本组三轮单线程解码 `77 万`帧/秒（`Zstd 15` 解码最快，约 `3,376 万`帧/秒）。五种方案均逐位还原全部帧。

[三轮结果与复测方法](benchmarks/Compare/README.md)

</details>

---

## 核心能力

| 模块 | 格式 / 魔数 | 保真范围 | 关键特性 |
|---|---|---|---|
| **谱面编解码与归档** | `SOAv3` / `BME3` | 四模式玩法（滑条误差 `0 px`）+ 可选 `--keep-converts` + Aspire 原文回退 | 零 ML 权重；内置 `12.84 KiB` Ranked 先验；`std_cabac` 单图 `O(1)` 切片直读；`38 B/张` SHA-256 有序索引 |
| **规范化玩法哈希** | `GP1` | 覆盖全部可解析 `.osu` 的编码无关玩法语义摘要 | 忽略 BOM、CRLF/LF、注释、Storyboard、音效命名及非玩法元数据（保留 Rush `crafted`） |
| **LSM 分层谱面存储** | `BME3` + `BMW2` | 与 `BME3` 相同，支持在线增删与崩溃恢复 | L0 CRC-32 追加写 WAL + L1 只读 `BME3` 分片、基础包零重编码挂载、Minor / Major 合并 |
| **回放帧与 `.osr` 封包** | `RPF9` / `OSE1` | `(t_f64, x_f32, y_f32, keys_u32, mode, seed)` 逐位无损（`BitEquals`）+ `.osr` 元数据无损保存 | 内置 `27.1 KiB` 量化 GRU（`h64_L1_K4`）、FFT/仿射/GLF32 坐标编码、x64 与 ARM64 SIMD 逐字节一致 |

### 谱面编解码（`SOAv3` / `BME3`）与玩法摘要（`GP1`）

- **四模式玩法语义建模**：剥离非玩法冗余（Storyboard、编辑器配置、配色、元数据、无操作绿线 TimingPoints、原生模式冗余音效串），对照 `osu.Game` 解码规则保真 `std / taiko / catch / mania` 全部玩法数据，涵盖 Std `[Events]` 休息段、Taiko 大连打鼓（`Finish = 4`）、`v3..v128` 谱面版本、Rush `crafted` 标签及精确 IEEE-754 `f64` 滑条长度。
- **经典物理与几何预测编码（零 ML 权重）**：Mode 0 统一 32-bit 二进制区间编码（`CABAC`），结合每图惰性 PAQ 逻辑混合、多物件 D4 翻转 LZ77 序列续接、滑条几何预测、红绿 TimingPoints 分拆、`32-LRU` 精确滑条长度以及 Mania 按轨分组与 `m_hbits` 活跃轨位编码。
- **随机直读与无状态单图 API**：`std_cabac` 熵编码流在 `GroupPcol` 固实分组内不经二次通用压缩，支持单图 `O(1)` 切片直读而无需解压同组其余谱面的 CABAC 流。内置由 **135,919 张 Ranked 标准谱面（34.53 亿次二进制决策）** 预校准的先验表（`12.84 KiB` / `13,153 B`），提供 `0 B` 先验头部的无状态单图编解码（`EncodeSingleMap` / `DecodeSingleMap`，仅 `5 B` 帧头），两遍流式打包 `5.17 GiB` 全集峰值工作集仅约 `456–767 MiB`。
- **跨模式转换、异常回退与 `GP1`**：`--keep-converts` 精确保留 `NewCombo` 及 `Taiko / Catch (NM+HR) / Mania` 转换器与 `LegacyScoreSimulator` 的全部隐式依赖，**3,000 张随机 `mode 0` 谱面实测 0 差异**（[逐行依赖审计](docs/CONVERSION_DEPENDENCIES.md)）。`--aspire reject|fallback` 自动拦截或原文回退极端谱面（`>2000` 锚点炸弹滑条、小数时间戳、Mania 同刻同列重复音符、`v128` 小数坐标等，Ranked 全集仅 `81 / 202,153 = 0.040%`）。`GameplayHash` 直接从 `.osu` 字节计算规范化玩法摘要（`GP1`）。

<details>
<summary><strong>展开 SOAv3 空间、时间与几何编码细节</strong></summary>

- **Mode 0 CABAC**：内置语料静态先验表（压缩后 `12.84 KiB`）+ 每图惰性初始化 PAQ 逻辑混合；真实 `P(2)`/`L(1)` 滑条尾与出口切向量追踪；11 档圆壳 `Y | X, R_est` 预测与 `[0, 512] × [0, 384]` 屏幕边界截断；同图 `D4-256` 规范化滑条形状 LRU 缓存；`L(1)` 八分圆壳预测；`P(2)` 弦优先 + Paeth 三切变精确整数旋转圆弧矢高预测；`B` 红锚点速度重置；自适应节拍时间流与滑条重复/长度标签统一编码。
- **TimingPoints 红绿分拆**：顺序完全保真，绿线对齐红线 `D=4` 节拍网格 + `16-LRU` 精确 `BeatLength` 缓存。
- **精确 `f64` 滑条长度**：`32-LRU`（逐位命中率 `91.8%`）+ 精确 `f64`/`f32` 节拍对齐（关闭 `--keep-converts` 时可选 `--snap-1e4` 允许 `<1e-4 px` 误差）。
- **Mania 专项优化**：按 `(Mode, KeyCount, BeatmapSetId, BeatmapId)` 分组 + `m_hbits` 子集位编码（仅对活跃轨输出 `1 bit`）。
- **列压缩后端**：默认 .NET 10 原生 `Brotli`（默认质量 `11`），或纯托管 `Zstd`（`--backend zstd`，默认等级 `15`，基于 `ZstdSharp.Port`）。

</details>

### 回放编解码（`RPF9` 与 `OsrEnvelope`）

- **逐位无损帧压缩**：精确保留 `(t_f64, x_f32, y_f32, keys_u32, mode, seed)` 并通过 `ReplayData.BitEquals` 校验，内置 CRC-32 完整性校验与非规范 IEEE-754 输入（`NaN`/`Inf`、非整数毫秒时间戳、`|x|, |y| >= 1e5`、`<2` 帧）的 raw-Brotli 自动无损回退。
- **内置量化运动先验与多路坐标编码**：内嵌 `27.1 KiB`（`27,769 B`）量化 GRU 模型（`h64_L1_K4`），支持加载外挂 `M9I8`/`M9I9` 模型（`h128_L2_K4`、`h256_L2_K4`）；融合按键折叠 `PAQ-v3` / 事件时钟编码、`mouse_tail_v2` + `262144` 点 FFT / 仿射网格拟合，以及面向 Touch Device 的 `GLF32-v2` 无网格 `float32` 编码。
- **跨平台确定性 SIMD**：共享 `DetMath` 查表算术、32 行交错 `int16` GEMV 与 1024 点分块 FFT，在 x64（`AVX-VNNI`、`AVX2`、标量）和 ARM64（`AdvSimd` NEON、标量）五条路径上输出逐字节一致。
- **无 LZMA 依赖 `.osr` 元数据封包**：`OsrEnvelope` 直接切分 `.osr` 二进制流，将头部、`LegacyOnlineID` 与 osu!lazer `LegacyReplaySoloScoreInfo` JSON 尾段（`version >= 30000001`）无损压缩为 `OSE1` Brotli 封包。

### LSM 分层存储引擎（`BeatmapStore`）

- **L0 崩溃安全 WAL（`delta.wal` / `BMW2`）**：CRC-32 帧校验追加日志，写入无状态单图 `SOAv3` 数据块、Aspire 原文回退与墓碑记录；支持启动截尾恢复、在线去重，以及写锁外编码的高并发读。
- **L1 只读 `BME3` 分片（`shards/shard_NNNNNN.bme`）**：支持 `BME3` 基础归档零重编码直接挂载（`ImportBaseShard` / `store init --base`）与原子 `manifest.json`（v2）切换。
- **分层合并**：Minor Compaction（`FlushWalToShard`，将 WAL 刷写为新 L1 分片，同时保留遮蔽旧分片的墓碑防止数据复活）与 Major Compaction（`CompactAll`，全量合并分片并物理回收墓碑与重复项）。

---

## 快速上手

> [!IMPORTANT]
> **身份标识与格式边界**：
> - **原文 SHA-256 与 `GP1`**：`BeatmapArchive` 与 `BeatmapStore` 始终按**原始 `.osu` 字节的 32 字节 SHA-256** 建立索引（包含 UTF-8 BOM、CRLF/LF 行尾与末尾换行），CLI `store get` / `delete` 需传入 64 位十六进制字符串。若需忽略 BOM、行尾或元数据差异比对玩法等价性，请使用 `GameplayHash`（`GP1`）。
> - **玩法保真与原文存储**：洁净谱面解码后仅还原玩法语义字段（不保留 Storyboard、编辑器书签与非玩法元数据）；若业务需要逐字节还原原始 `.osu` 文本，请另行保存原件或残差补丁。`--aspire fallback` 条目按精确原始字节存储，在 `BeatmapArchive` 中通过 `TryGetAspireRaw` 读取（`BeatmapStore.TryGetGameplay` 读取时会自动解析回退条目）。
> - **当前容器版本**：仅接受 `BME3` 归档、`BMW2` 日志与 v2 `manifest.json`（早期按 MD5 索引的 `BME1` / `BME2` / `SOAv2` 已移除）。

### CLI 用法

需安装 **.NET 10 SDK**。运行命令或压测前请先以 `Release` 构建：

```bash
dotnet build -c Release BeatmapEnc.slnx

# 1. 流式打包为 SHA-256 索引的 BME3 归档（两遍扫描，低内存占用）
# 均衡高速查询（Zstd-15, grp=64）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_z15.bme \
  --backend zstd --quality 15 --group-size 64 --aspire fallback

# 极致压缩密度（Brotli-11, grp=256）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_b11_g256.bme \
  --backend brotli --quality 11 --group-size 256 --aspire fallback

# 完整跨模式转换保真（std -> taiko / catch NM+HR / mania，保留 NewCombo + crafted）
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_converts.bme \
  --backend zstd --quality 15 --group-size 64 --keep-converts --aspire fallback

# 2. 全量往返玩法校验 + 随机 SHA-256 查询压测
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify ranked_z15.bme \
  --zip ranked.zip --queries 10000

# 规范化玩法 SHA-256（GP1，独立于 BOM / 行尾 / 元数据 / 压缩格式）
dotnet run --project src/BeatmapEnc.Cli -c Release -- gameplay-hash ranked.zip --compare other.zip

# 3. LSM 分层存储引擎（L1 只读 BME3 分片 + L0 可写 CRC-32 WAL）
dotnet run --project src/BeatmapEnc.Cli -c Release -- store init ./my_store \
  --base ranked_converts.bme --backend zstd --quality 15 --group-size 64 --keep-converts
dotnet run --project src/BeatmapEnc.Cli -c Release -- store put ./my_store incoming_maps.zip   # 单张 .osu / 目录 / .zip
dotnet run --project src/BeatmapEnc.Cli -c Release -- store get ./my_store <sha256_hex> --out restored.osu
dotnet run --project src/BeatmapEnc.Cli -c Release -- store delete ./my_store <sha256_hex>
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store                # Minor: WAL -> 新 L1 分片
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store --major        # Major: 全量合并并回收墓碑
dotnet run --project src/BeatmapEnc.Cli -c Release -- store status ./my_store
dotnet run --project src/BeatmapEnc.Cli -c Release -- store bench ./my_store --queries 5000

# 4. 回放编解码基准（.rrec 目录，二进制输入格式见 docs/RPF9.md）
dotnet run --project src/BeatmapEnc.Cli -c Release -- replay bench-bin ./samples --iters 3
```

### C# 类库调用

```csharp
using System.IO;
using System.Security.Cryptography;
using BeatmapEnc;
using BeatmapEnc.Replay;

byte[] rawOsuBytes = File.ReadAllBytes("map.osu");
byte[] rawSha256 = SHA256.HashData(rawOsuBytes);

// 规范化玩法摘要（GP1，不受 BOM / CRLF / 非玩法元数据影响）
string gp1Hex = GameplayHash.ComputeHex(rawOsuBytes);

// 1) 单文件只读 BME3 归档（32 字节 SHA-256 索引）
using var archive = new BeatmapArchive("ranked_converts.bme");
if (archive.TryGetGameplay(rawSha256, out DecodedBeatmap? beatmap))
{
    // 导出精简玩法 .osu 文本供 osu.Game LegacyBeatmapDecoder 读取，或直接消费 DecodedBeatmap
    string osuText = OsuParser.ToOsuText(beatmap!);
}
else if (archive.TryGetAspireRaw(rawSha256, out byte[]? fallbackRawOsu))
{
    // --aspire fallback 条目的精确原始 .osu 字节
}

// 2) 无状态单图压缩（内置 Ranked 先验、0 B 先验头，适合数据库字段 / Redis / 二维码）
ParsedBeatmap parsed = OsuParser.Parse(rawOsuBytes);
byte[] singleBlob = BeatmapArchive.EncodeSingleMap(parsed, BmeBackend.Zstd, quality: 15, keepConverts: true);
DecodedBeatmap singleDecoded = BeatmapArchive.DecodeSingleMap(singleBlob);

// 3) LSM 分层读写存储引擎（并发读、崩溃安全 WAL、后台合并）
using var store = BeatmapStore.OpenOrCreate("./my_store", new BeatmapStoreOptions
{
    Backend = BmeBackend.Zstd,
    Quality = 15,
    GroupSize = 64,
    KeepConverts = true,
});
store.Put(rawOsuBytes);
if (store.TryGetGameplay(rawSha256, out DecodedBeatmap? storedMap))
{
    // 跨 L0 WAL 与 L1 BME3 分片亚毫秒随机读取（含 Aspire 回退条目自动解析）
}
store.FlushWalToShard(); // Minor Compaction

// 4) 回放帧逐位无损往返 + 零 LZMA 依赖 .osr 元数据封包
var replay = new ReplayData(mode: 0, seed: 42, frames: [new(0, 256, 192, 0), new(16, 257, 192, 1)]);
byte[] rpf9Blob = ReplayCodec.Encode(replay);
bool exact = ReplayCodec.Decode(rpf9Blob).BitEquals(replay);

// 可选：切分 .osr 文件并以 Brotli 封装头部与 osu!lazer ScoreInfo JSON 尾段
// OsrParts parts = OsrEnvelope.Split(File.ReadAllBytes("score.osr"));
// byte[] metaEnvelope = OsrEnvelope.CompressMetadata(in parts);
```

<details>
<summary><strong>C# API 迁移对照表（旧名称 → 新名称）</strong></summary>

升级时请按下表替换旧符号并重新编译调用方。命名空间与二进制格式保持不变，既有 `BME3` 归档与 `RPF9` 回放数据无需重新编码。

| 模块 | 旧名称 | 新名称 |
|---|---|---|
| **谱面** | `SoaV3Codec` | `BeatmapCodec` |
| **谱面** | `BmeV2Archive` | `BeatmapArchive` |
| **谱面** | `BmeV2Stats` | `BeatmapArchiveStats` |
| **谱面** | `BmeV2ZipPackResult` | `BeatmapZipPackResult` |
| **解析** | `HasV128FracCoord` | `HasUnsupportedFractionalCoordinates` |
| **回放** | `Rpf9Codec` | `ReplayCodec` |
| **回放** | `Rpf9Model` | `ReplayModel` |
| **回放** | `Rpf9Options` | `ReplayOptions` |
| **回放** | `Rpf9EncodeStats` | `ReplayEncodeStats` |
| **回放** | `TryMouseTailV2` | `TryMouseTail` |
| **回放** | `TryRpf6ClockFallback` | `TryEventClockFallback` |
| **回放** | `UsedRpf6Clock` | `UsedEventClock` |

</details>

---

## 选型建议

除特别标注外，下表均为当前 **BME3（32 字节 SHA-256 索引）** 与 **RPF9** 的实测结果：

| 使用场景 | 推荐配置 | 实测体积 / 压缩比 | 速度与说明 |
|---|---|---|---|
| **极致归档密度** | `GroupPcol` · `brotli-11` · `grp=256` | **`279.98 MiB` · `18.91×`**<br /><sub>202,153 张 Ranked · `1,452 B/张`</sub> | 原生模式玩法（`0 px` 误差）· `81` 张原文回退 |
| **生产归档 + 转换保真** | `GroupPcol` · `zstd-15` · `grp=64` · `--keep-converts` | **`307.73 MiB` · `17.21×`**<br /><sub>202,153 张 Ranked · `1,596 B/张`</sub> | **`p50 = 325 µs`**（`p95 = 957 µs`）· **0 / 3,000** 转换差异 |
| **高密度转换归档** | `GroupPcol` · `brotli-11` · `grp=64` · `--keep-converts` | `49.42 MiB` · `17.68×`<br /><sub>19,977 张 `server-074`（202k 历史 BME2 为 `302.2 MiB`）</sub> | `p50 = 728 µs` · 比 `zstd-15` 体积更小 |
| **在线可读写存储** | `BeatmapStore`（`zstd-15` · `grp=64` · `KeepConverts`） | **`357.93 MiB`**（2 个 L1 分片）<br /><sub>去重后 222,122 个不同 SHA-256（`202k + 074`）</sub> | `1,210 张/秒` WAL 写入 · **`p50 = 342 µs`**（启动 `0.18 s`） |
| **无状态单图 / KV / QR** | `EncodeSingleMap` / `DecodeSingleMap` | **`3.06 KiB/张` · `12.70×`**<br /><sub>500 张标准图 · `zstd-15` · `keepConverts`</sub> | `0 B` 先验头 · 编码 `1,032 张/秒` · 解码 `2,131 张/秒` |
| **逐位无损回放帧** | `ReplayCodec`（内置 `h64_L1_K4`） | **`12.33 bit/帧`**<br /><sub>40 条标准回放 · 比 `.osr` 帧流小 68.1%</sub> | [编码 `32.1 万` · 解码 `69.0 万`帧/秒](benchmarks/Osr/README.md)（外挂 `h128`/`h256` 可再缩 `2%–4%`） |

---

## 离线二维码谱面

由于 `BeatmapArchive.EncodeSingleMap` 直接使用内置 135k-Ranked 先验（先验头部 `0 B`），绝大多数 osu! 谱面压缩后远小于单个 **Version 40 二维码的 `2,953 B` 容量**——可将**整张可游玩谱面装进单张离线二维码，无需链接、服务器或网络**。

下方两张示例采用 RFC 9285 Base45 与原生 QR 字母数字模式（`BME3:<BID>:<Base45>`），均通过完整往返验证（`PNG → OpenCV 扫码 → Base45 解码 → DecodeSingleMap → BeatmapCodec.Verify = 0 px 误差`）：

| 谱面 | 原始 `.osu` | `gzip -9` | **SOAv3** | 压缩比 | 二维码规格 |
|---|---:|---:|---:|---:|---|
| **Mou Ii kai? [Rain]**<br /><sub>THE ORAL CIGARETTES · Std · 555 objs · `BID 1695382`</sub> | 19,728 B | 5,991 B<br /><sub>需 3 张</sub> | **1,505 B** | **13.1×** | **QR v29**<br /><sub>`133×133`</sub> |
| **Triumph & Regret [Regret]**<br /><sub>typeMARS · Mania 4K · 3,853 notes · `BID 767046`</sub> | 128,170 B | 16,645 B<br /><sub>需 6 张</sub> | **1,334 B** | **96.1×** | **QR v27**<br /><sub>`125×125`</sub> |

<table>
  <tr>
    <td align="center" width="50%">
      <img src="assets/qr_mou_ii_kai_1695382.png" width="360" alt="Mou Ii kai? [Rain] 离线二维码谱面" /><br />
      <sub><strong>Mou Ii kai? [Rain]</strong> · osu!std · <code>19,728 B → 1,505 B</code>（13.1×）</sub>
    </td>
    <td align="center" width="50%">
      <img src="assets/qr_triumph_regret_767046.png" width="360" alt="Triumph & Regret [Regret] 离线二维码谱面" /><br />
      <sub><strong>Triumph & Regret [Regret]</strong> · osu!mania 4K · <code>128,170 B → 1,334 B</code>（96.1×）</sub>
    </td>
  </tr>
</table>

---

## 扩展与历史实测数据

顶部图表与选型表对应当前 **BME3（32 字节 SHA-256 索引）** 与 **RPF9** 的实测结果。索引键从 16 字节 MD5（`BME2`）升级为 32 字节 SHA-256（`BME3`）的固定开销严格为 `+16 B/张`（`202,153` 张合计 `+3.08 MiB`）。下方折叠区保留 `BME3` LSM 全链路压测及早期 `BME2 / BME1` 多配置扫描数据，供消融对照参考。

<details>
<summary><strong>BME3 LSM 分层存储引擎端到端实测 — 222,122 个不同原文 SHA-256（Zstd-15, grp=64, KeepConverts）</strong></summary>

将 202k Ranked `BME3` 归档（`zstd-15`、`grp=64`、`--keep-converts`）作为 L1 基础分片（`shard_000001.bme`）零重编码挂载，并将 `server-074-fixed.zip`（`19,977` 张）作为在线增量写入 `BMW2` WAL：

| 阶段 | 耗时 / 吞吐 | 落盘体积 | 延迟与说明 |
|---|---:|---:|---|
| **挂载 L1 基础包**<br /><sub>`store init --base ranked-sha256.bme`</sub> | **`0.99 s`** | `307.73 MiB`<br /><sub>`202,072` 洁净 + `81` 回退</sub> | 零重编码直接挂载 |
| **L0 WAL 实时写入**<br /><sub>`store put server-074-fixed.zip`</sub> | **`16.51 s`**<br /><sub>`1,210 张/秒`</sub> | **`53.50 MiB`**<br /><sub>`delta.wal`（`BMW2`）</sub> | 自动去重 `8` 张原文相同谱面 · 新增 `19,969` 个 SHA-256 |
| **L0 + L1 混合查询**<br /><sub>`222,122` 张 · `1,000` 次随机</sub> | `0.388 s` 启动<br /><sub>含 CRC-32 回放</sub> | — | **`p50 = 334.3 µs`** · `p95 = 988.6 µs` · `p99 = 1,753.2 µs` |
| **Minor 合并**<br /><sub>`store compact` → `shard_000002.bme`</sub> | **`8.33 s`**<br /><sub>`2,399 张/秒`</sub> | `53.50 → 50.20 MiB` | WAL 刷写为只读 L1 `BME3` 分片 |
| **合并后全库状态**<br /><sub>`222,122` 张 · `2` 个 L1 分片</sub> | **`0.180 s`** 启动 | **`357.93 MiB`**<br /><sub>`221,977` 洁净 + `145` 回退</sub> | **`p50 = 342.0 µs`** · `p95 = 925.2 µs` · `p99 = 1,307.3 µs` |

*（早期在 `BME2` 上采用 `brotli-11` `grp=64`、未开启 `KeepConverts` 的同规模实测总体积为 `328.56 MiB` / `18.77×`，`p50 = 424.3 µs`。）* 已通过 WAL 断电截尾恢复、L1 墓碑跨 Minor Compaction 防复活、6 读线程 + 实时写并发、Major Compaction 全量合并与墓碑物理回收及 100% 往返校验。

</details>

<details>
<summary><strong>2024 年前 Ranked 全集多配置对照 — 202,153 张谱面（历史 BME2 / 16 字节 MD5 索引）</strong></summary>

全部配置启用 `--aspire fallback` 完整覆盖 **202,153 张**谱面（`202,072` 洁净 + `81` 回退 = `0.040%`；`119,003,984` HitObjects），含 `4.24 MiB` 16 字节排序索引（升级为 `BME3` 32 字节 SHA-256 索引后固定增加 `+3.08 MiB`，对应 `brotli-11` `grp=256` 实测 `279.98 MiB`）。模式分布：Std `135,957`（`60.42M` 物件）、Taiko `32,385`（`22.23M` 物件）、Catch `10,725`（`5.07M` 物件）、Mania `23,086`（`31.28M` 物件）。

| 配置（`SOAv3 / BME2`） | 落盘体积 | 相对原文 | 相对 ZIP | 打包 / 峰值内存 | 随机解码 (10k) `p50 / p95 / p99` | 全量校验 |
|---|---:|---:|---:|---:|---:|---|
| 原始 `.osu` | 5,295.52 MiB<br /><sub>27,468 B/张</sub> | 1.00× | — | — | — | — |
| `ranked.zip` (DEFLATE) | 1,443.29 MiB<br /><sub>7,486 B/张</sub> | 3.67× | 1.00× | — | — | — |
| `PerMap` · `brotli-11` · `exact_f64` | **309.835 MiB**<br /><sub>1,607 B/张</sub> | **17.09×** | 4.66× | 161.5 s<br /><sub>**456.5 MiB**</sub> | **220.2** / 808.7 / 1,332.1 µs | — |
| `GroupPcol` · `zstd-15` · `grp=64` | **284.325 MiB**<br /><sub>1,475 B/张</sub> | **18.63×** | 5.08× | **142.9 s**<br /><sub>688.0 MiB</sub> | **299.3** / 989.0 / 1,839.6 µs | **202,072+81**<br /><sub>0 px 误差</sub> |
| `GroupPcol` · `brotli-11` · `grp=64` | **281.923 MiB**<br /><sub>1,462 B/张</sub> | **18.78×** | 5.12× | 190.4 s<br /><sub>766.7 MiB</sub> | 476.0 / 1,215.4 / 1,914.2 µs | **202,072+81**<br /><sub>0 px 误差</sub> |
| **`GroupPcol` · `brotli-11` · `grp=256`** | **276.924 MiB**<br /><sub>**1,436 B/张**</sub> | **19.12×** | **5.21×** | 158.4 s<br /><sub>705.4 MiB</sub> | 901.1 / 3,618.5 / 5,074.1 µs | — |
| **`GroupPcol` · `brotli-11` · `grp=64` · `keep_converts`** | **302.202 MiB**<br /><sub>1,568 B/张</sub> | **17.52×** | 4.78× | 174.9 s<br /><sub>760.6 MiB</sub> | 572.5 / 1,523.7 / 2,437.5 µs | **202,072+81**<br /><sub>0 px 误差</sub> |

</details>

<details>
<summary><strong>server-074-fixed.zip 与早期 SOAv2 / BME1 基线 — 19,977 张谱面（历史 MD5 索引）</strong></summary>

数据集：`server-074-fixed.zip`（**19,977 张**，`873.81 MiB` raw，`218.19 MiB` ZIP；在当前 `BME3` 下采用 `brotli-11`、`grp=64`、`--keep-converts` 实测落盘为 `49.419 MiB` / `17.68×`，`p50 = 727.8 µs`）。字节级无损对照：`zip (deflate-4)` **`218.19 MiB`**（`4.00×`），`raw zstd-15+dict` **`167.09 MiB`**（`5.23×`），`solid lf zstd-19` **`147.87 MiB`**（`5.91×`）。

| 配置 | 样本范围 | 落盘体积 | 压缩比 | 随机解码 `p50 / p95` | 说明 |
|---|---|---:|---:|---:|---|
| `SOAv3 GroupPcol` · `brotli-11` · `grp=64` | 全量 19,977<br /><sub>`+64 回退`</sub> | **45.897 MiB** | **19.04×** | 710.3 / 1,880.0 µs | 原生 + Breaks + 大连打鼓 |
| `SOAv3 GroupPcol` · `zstd-15` · `grp=64` | 全量 19,977<br /><sub>`+64 回退`</sub> | **46.713 MiB** | **18.71×** | **423.5** / 1,164.1 µs | `--prior pretrained`（`PriorBytes = 0`） |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=64` · `keep_converts` | 全量 19,977<br /><sub>`+64 回退`</sub> | **49.069 MiB** | **17.81×** | 726.9 / 1,946.4 µs | **100% 跨模式转换**（`0 / 3,000` 差异） |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=256` · `exact_f64` | 洁净 19,892 | **43.186 MiB** | **19.15×** | 1,028.4 / 3,040.1 µs | 精确 IEEE-754 滑条长度 |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=256` · `snap_1e4` | 洁净 19,892 | **42.630 MiB** | **19.40×** | 1,192.8 / 3,756.5 µs | 允许 `<1e-4 px` 滑条长度误差 |
| `SOAv2 PerMap` · `z15+dict` · `exact_f64` | 历史 BME1 | 57.137 MiB | 14.48× | **27.3** / 88.3 µs | 已移除的旧版基线 |

真实 `osu.Game` 转换器对齐测试（从归档解出 3,000 张随机 `mode 0` 谱面）：`TaikoBeatmapConverter` **0/3,000**、`CatchBeatmapConverter + CatchBeatmapProcessor`（NM / HR）**0/3,000**、`ManiaBeatmapConverter` **0/3,000**（`--keep-converts` 在 `grp=64` 净成本 `+3.25 MiB` / `+7.4%`）。RTX 5060 上的 `CompactCFGRU` + 算术编码神经混合探针显示，在纯经典 `SOAv3` 基础上预计仅余约 `0.4–1.0 MiB` 净空间。

</details>

完整消融实验、分列熵统计、16–256 张分组曲线与神经网络混合探针记录在 [benchmarks/summary.md](benchmarks/summary.md) 和 [benchmarks/results.json](benchmarks/results.json)。

---

## 开发与验证

### 代码入口与测试

- **谱面链路**：[OsuParser](src/BeatmapEnc/OsuParser.cs) → [BeatmapCodec](src/BeatmapEnc/BeatmapCodec.cs)（`SOAv3`）→ [BeatmapArchive](src/BeatmapEnc/BeatmapArchive.cs)（`BME3`）/ [BeatmapStore](src/BeatmapEnc/BeatmapStore.cs)（LSM）+ [GameplayHash](src/BeatmapEnc/GameplayHash.cs)（`GP1`）。
- **回放链路**：[ReplayCodec](src/BeatmapEnc/Replay/ReplayCodec.cs)（`RPF9`）+ [OsrEnvelope](src/BeatmapEnc/Replay/OsrEnvelope.cs)（`OSE1`）。
- **跨平台一致性**：Windows x64（`AVX-VNNI` / `AVX2` / 标量）与 QEMU ARM64（`NEON` / 标量）五条路径均通过 `50/50` 单元测试，并在 40 条真实回放上逐字节交叉解码一致。

```powershell
# 运行完整测试套件
dotnet test BeatmapEnc.slnx -c Release -m:1

# 验证标量回退路径一致性（禁用 x64/ARM64 硬件内在函数）
$env:DOTNET_EnableHWIntrinsic = '0'
dotnet test BeatmapEnc.slnx -c Release -m:1
Remove-Item Env:DOTNET_EnableHWIntrinsic
```

### 目录结构

```text
beatmap_enc/
├── BeatmapEnc.slnx
├── src/
│   ├── BeatmapEnc/                         # 核心纯托管 .NET 10 类库（仅依赖 ZstdSharp.Port）
│   │   ├── Data/
│   │   │   ├── ranked_prior_v3.br          # 内置 135k-Ranked CABAC 预校准先验表（12.84 KiB）
│   │   │   └── rpf9_jxy_h64_L1_K4.br       # 内置 RPF9 量化 GRU 运动模型（27.1 KiB）
│   │   ├── Replay/                         # RPF9 编解码器、时钟/运动/尾部/GLF32 与 OsrEnvelope
│   │   ├── Beatmap.cs                      # ParsedBeatmap / DecodedBeatmap 模型与 ToParsed()
│   │   ├── OsuParser.cs                    # .osu 解析、Aspire 过滤、TP 裁剪与 ToOsuText()
│   │   ├── DetMath.cs                      # SOAv3 与 RPF9 共享的跨平台确定性数学函数
│   │   ├── BitPrimitives.cs                # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── RangeCoder.cs                   # 32-bit 进位传播二进制区间编码器与 PAQ 查找表
│   │   ├── BeatmapCodec.cs                 # SOAv3 四模式编解码（CABAC + D4-LZ77 + 滑条几何）与 Verify()
│   │   ├── BeatmapArchive.cs               # BME3 单文件容器、流式打包与无状态单图 API
│   │   ├── BeatmapStore.cs                 # LSM 分层存储引擎（L0 BMW2 WAL + L1 BME3 分片 + 合并）
│   │   └── GameplayHash.cs                 # 规范化玩法 SHA-256（GP1，直读 .osu）
│   └── BeatmapEnc.Cli/
│       ├── Program.cs                      # pack / verify / store / gameplay-hash / replay CLI
│       └── ReplayBenchmark.cs              # .rrec 回放基准运行器
├── tests/BeatmapEnc.Tests/                 # 单元测试、GP1 哈希、BME3/Store 与 RPF9 SIMD/标量一致性测试
├── assets/                                 # 标题图、响应式 SVG/PNG 基准图表与离线二维码谱面
├── docs/
│   ├── RPF9.md                             # RPF9 模块架构、SIMD GEMV/FFT 细节与 .rrec CLI 格式
│   └── CONVERSION_DEPENDENCIES.md          # Taiko / Catch / Mania 转换隐式依赖逐行源码审计
├── benchmarks/
│   ├── Compare/                            # 与 DEFLATE / Brotli / Zstd / XZ 的独立单条对照基准
│   ├── Osr/                                # 原始 .osr 帧流、.osr 重编码与 RPF9 成对吞吐对照
│   ├── e2e.md                              # 三轮 x64 优化耗时、QEMU ARM64 验证与 Ranked BME3 实测
│   ├── summary.md                          # SOAv3 完整实验与消融报告
│   └── results.json                        # 结构化基准数据
├── research/                               # 研究用 Python 实验脚本（基线、分模式探针、神经混合）
├── README.md                               # 英文文档
└── README.zh-CN.md                         # 简体中文文档
```

### 文档索引

| 文档 | 主题 | 核心内容 |
|---|---|---|
| [docs/RPF9.md](docs/RPF9.md) | `回放` | RPF9 模块架构、交错 SIMD GEMV 与分块 FFT、160 条回放测试及 `.rrec` 输入规范 |
| [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md) | `跨模式转换` | `osu.Game` Taiko / Catch / Mania 转换器隐式依赖逐行源码审计 |
| [benchmarks/Osr/README.md](benchmarks/Osr/README.md) | `.osr` | 40 条标准 `.osr` 回放的帧流体积与单线程成对编解码吞吐 |
| [benchmarks/Compare/README.md](benchmarks/Compare/README.md) | `通用对照` | 与 DEFLATE、Brotli 6、Zstd 15、XZ/LZMA2 6 的单图与单回放对照 |
| [benchmarks/e2e.md](benchmarks/e2e.md) | `端到端 / ARM64` | 三轮 x64 优化耗时对照、QEMU ARM64 一致性校验与 Ranked BME3 实测 |
| [benchmarks/summary.md](benchmarks/summary.md) | `实验与消融` | SOAv3 完整消融实验、分列熵分析与神经网络混合压缩探针 |
