# RPF9 高性能 C# 回放编解码器（`BeatmapEnc.Replay`）

零新增 NuGet 依赖的 .NET 10 逐位无损回放压缩实现（`t_f64, x_f32, y_f32, keys_u32, mode, seed`），内嵌 `27.1 KiB` 量化运动先验模型（`Data/rpf9_jxy_h64_L1_K4.br`），同时支持加载外挂 `M9I8` / `M9I9` 模型（如 `h128_L2_K4`、`h256_L2_K4`）。

## 组成模块

- `src/BeatmapEnc/Replay/ReplayModels.cs`：`ReplayFrame`（20 B `<dffI`）、`ReplayData`、`ReplayOptions`、`ReplayEncodeStats`、`Rpf9Crc32`、`Rpf9Brotli`、`Rpf9Planes`。
- `src/BeatmapEnc/Replay/OsrEnvelope.cs`：无 LZMA 依赖的 `.osr` 二进制切分器与 `OSE1` Brotli 元数据封包（精确保留 header、`LegacyOnlineID` 与 `version >= 30000001` 的 `LegacyReplaySoloScoreInfo` JSON 附加段）。
- `src/BeatmapEnc/Replay/ReplayModel.cs`：`M9I8` / `M9I9` 模型解析、确定性 Q12/Q20 查找表，以及按 SIMD 路径选择的交错或行主序权重。
- `src/BeatmapEnc/Replay/Rpf9ClockCoder.cs`：按键折叠（`k ^ ((k >> 2) & 3)`）+ 差值表自适应 `PAQ-v3` 时钟编码与 `RPF6.events` 回退。
- `src/BeatmapEnc/Replay/Rpf9MotionCoder.cs`：联合帧级量化 GRU + 合并单符号 CDF（`TOTAL = 1 << 22`）+ rANS 编解码；使用 32 行交错的 AVX2、AVX-VNNI 或 ARM64 NEON 整数 GEMV，保留逐段扩宽与标量回退、`K=4` 展开 CDF 与围绕 `ve_r` 的指数-二分搜索。
- `src/BeatmapEnc/Replay/Rpf9TailCoder.cs`：零外挂表 IEEE-754 float32 坐标拟合与无损残差编码（`tag=1` 仿射、`tag=3/4` 周期相位排序、`tag=5` 设备 `10/3`、`tag=6` RPF5 条件残差、`tag=7` delta-1、`tag=9` `mouse_tail_v2` + `residual8.drift`（`mode=16`）、`tag=10` 原始位面回退），含精确 `262144`-pt FFT 频谱寻峰。
- `src/BeatmapEnc/Replay/Rpf9Glf32Coder.cs`：`GLF32-v2` 无网格 float32 联合坐标编码（面向 Touch Device / 无格点漂移浮点）。
- `src/BeatmapEnc/Replay/ReplayCodec.cs`：`RPF9` 容器、CRC-32 校验、边界防御与非规范输入的 raw-Brotli 无损回退。

## C# 用法

```csharp
using BeatmapEnc.Replay;

// 编码 / 解码（默认内嵌 27.1 KiB h64_L1_K4 模型）
byte[] blob = ReplayCodec.EncodeWithStats(replay, out var stats);
ReplayData decoded = ReplayCodec.Decode(blob);
bool exact = decoded.BitEquals(replay);

// 加载外挂更大模型（M9I8 / M9I9）
var h128 = ReplayModel.LoadFromFile("jxy_bulk_h128_L2_K4.br");
byte[] smaller = ReplayCodec.Encode(replay, h128);

// 单独切分/无损保存 .osr 头与 LegacyReplaySoloScoreInfo JSON 尾段
OsrParts parts = OsrEnvelope.Split(rawOsrBytes);
byte[] meta = OsrEnvelope.CompressMetadata(in parts);
byte[] rebuilt = OsrEnvelope.DecompressMetadata(meta, parts.FrameLzma).Assemble();
```

## CLI 基准

递归读取目录下的 `.rrec`，按相对目录分组。每个文件以 10 字节小端头开始，依次为模式 u8、种子 u32、原始帧流压缩字节数 i32、触屏标记 u8。随后至少一帧，每帧 20 字节，依次为时间 f64、X 和 Y 各 f32、按键 u32。示例中的 samples 目录需自行提供。

每组编码一次，解码取多轮最短耗时，首轮计入逐位校验。`--dump-tags` 跳过没有坐标标签的 raw 回退，汇总仍计入 raw。与 [E2E 对照](../benchmarks/e2e.md) 的计时口径不同。

```powershell
dotnet run --project src/BeatmapEnc.Cli -c Release -- replay bench-bin ./samples --iters 3 --dump-tags
```

可用 `--model <model.br>` 指定模型，或用 `--no-glf` 关闭 GLF32 候选。

## 历史 Release 实测（单线程，100% 逐位无损）

基准集为 160 条 `mode 0` 真实回放（`1,511,352` 帧：`01_bulk40` / `02_loc59` / `03_ext21` / `04_ck40`）与 29 条 Touch Device 回放（`427,154` 帧）。`.osr` 基线加权均值 `39.46 b/f`（帧流 LZMA，不含 `.osr` 头与 JSON 尾段）。

| 配置 | 模型体积 | 加权码率 (160 条) | 相对 `.osr` | 编码 (`ms/10k`) | 解码 (`ms/10k`) | 吞吐 |
|---|---:|---:|---:|---:|---:|---:|
| **`h64_L1_K4`（内置默认）** | `27.1 KiB` | **`12.9506 b/f`** | **`3.05×`（-67.2%）** | `132.8 ms` | **`23.3 ms`** | **`429k f/s`** |
| `h128_L2_K4`（外挂 `M9I8`） | `170.0 KiB` | **`12.6725 b/f`** | **`3.11×`（-67.9%）** | `191.6 ms` | **`82.3 ms`** | **`122k f/s`** |
| `h256_L2_K4`（外挂 `M9I9`） | `616.8 KiB` | **`12.4943 b/f`** | **`3.16×`（-68.3%）** | `334.1 ms` | **`218.4 ms`** | **`46k f/s`** |
| `TD 29`（`glf=26/29`） | `27.1 KiB` | **`28.2700 b/f`** | **`1.80×`（-44.4% vs `50.87`）** | `121.6 ms` | **`9.0 ms`** | **`1.12M f/s`** |

说明：`h64` 较此前未优化 Numba 原型（`67.3 ms/10k`）快 **`2.89×`**，`h128` 快 **`4.20×`**，`h256` 快 **`7.38×`**。分项耗时（`h64`）：`clk ≈ 1.92 ms`、`mot ≈ 20.79 ms`、`tail ≈ 1.11 ms`、`crc ≈ 0.40 ms`。与 Python 对比时，`01_bulk40` / `03_ext21` / `04_ck40` 均略优（`-0.10`～`-0.13 b/f`），`02_loc59` 因未内嵌 `7.5 KiB` 的 `rpf8` 专用坐标查找表多 `+0.24 b/f`。

## 算术一致性与 ARM64 验证

SOAv3 的 CABAC 表、圆弧预测与 RPF9 的模型、相位和频谱计算共用 `src/BeatmapEnc/DetMath.cs`。角度函数针对编码器的有限输入，超大角度（绝对值超过 1048576 弧度）先按双精度 2π 取余，精度有限。容器布局未改动。历史数据若恰好落在预测舍入边界，仍需用旧文件交叉解码验证。

RPF9 自动选择 AVX2、ARM64 AdvSimd 或标量。宽输入超出 ±16384 时使用长整型路径，避免截断。GRU 切换后本条回放不再使用短整型隐藏状态。仅 Y 分支越界时可逐帧回退。

在 x64 和 ARM64 原生 .NET 10 下分别运行 `dotnet test -c Release`，再在新进程设置 `DOTNET_EnableHWIntrinsic=0` 后重跑。固定摘要来自 Windows x64 修改三角函数前的合成样本。测试覆盖圆弧谱面、400 帧回放、极端坐标跳变和全部 CABAC 表项。ARM64 交叉编译无法验证 NEON 执行结果。上方性能数据为此前测量。

QEMU 11.2 TCG（Cortex-A72，Alpine 3.22 aarch64，.NET 10.0.12，InvariantGlobalization，关闭分层编译）实测 NEON 开启和禁用各 50/50 通过。JIT 反汇编确认 GemvPackedNeon、GemvI16HiddenNeon 和 FftStages 均生成，FFT 向量乘法与加减法分开。QEMU 只验证功能。最新性能与样本见 [E2E 对照](../benchmarks/e2e.md)。

## GEMV 与 FFT

- 参考 [ggml 的分块交错布局](https://github.com/ggml-org/llama.cpp/blob/master/ggml/src/ggml-cpu/repack.cpp)，只在模型加载时重排内存中的 int16 副本。每块 32 个输出，x64 每次广播两个输入，ARM64 每次广播一个。保留 Q12 权重和标量计算用的原始转置矩阵，模型文件与回放格式不变。
- 仅当行数为 32 的倍数且每行满足 `sum(abs(w)) * max(abs(x)) <= int.MaxValue` 时使用交错布局。输入与 Y 分支的界为 16384，隐藏状态的界为 4096。每个向量通道独立累加一行，最后扩宽到 int64 加偏置。任一行不满足时整块矩阵沿用原内核。
- 两种实输入 FFT 直接写入位反转后的桶。前 10 级按 1024 点分块处理，后续跨块合并。各级旋转因子从 (1,0) 按原递推顺序独立生成，线程安全地按需缓存，65536 点约 1 MiB，使用 262144 点后合计约 4 MiB，进程内共享。仅并行计算相互独立的蝶形。测试使用改动前两种长度所有实部和虚部的原始字节摘要。

## 仿射拟合与运动解码

- 仿射拟合按平移量复用取整后的网格坐标，用向量计算候选步长对应的乘积和命中数。乘积先按 float32 舍入，再减去或加上偏移，候选顺序保持不变。粗筛只需要最大命中数，达到满分时结束当前平移量的搜索。
- 有限偏移量取排序后下标 `n/2` 对应的上中位数。AVX2 对 32 至 512 个元素按 8 路比较掩码重排，按小于、等于枢轴的计数选择下一段。先处理余数，使两端的向量写入始终分离或完全重合。分区总量超过预算时转标量选择。包含负零时直接排序，保持正负零的位模式。ARM64 使用向量化评分和标量选择。
- 运动输入复用前一帧已量化的历史速度、速率和差分特征，首帧绝对位置不计入位移。按键间隔为 0 到 1000 的整数毫秒，查表时沿用同一确定性对数公式。
- Y 输出层按每行实际累加的权重绝对值之和计算安全界限。AVX2 每 64 列重置 8 个通道，NEON 每 32 列重置 4 个通道。两种布局取较严格的界限，最大为 32767。只要有一项越界，整次投影使用原始长整数值。
- 两个坐标轴复用解码查找，将逃逸符号作为最后一个区间，右端点固定为总频数。普通符号不再预先计算逃逸区间左端点。四种窗口宽度均使用改动前的固定字节流测试两端、逃逸和连续静止帧。
