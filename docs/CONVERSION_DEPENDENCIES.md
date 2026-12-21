# 跨模式转换（Taiko / Catch / Mania）隐式依赖详解

默认核心模式（不带 `--keep-converts`）只保证**原生模式游玩语义等价**。若需要将存储的 `mode 0`（osu!std）谱面实时转换为 `taiko`（mode 1）、`catch/CTB`（mode 2）或 `mania`（mode 3），许多看起来像“表现层”的字段实际上会改变转换分支、浮点精度或 PRNG 调用序列。

本文所有结论均对照 `g0v0`（基于 osu!lazer）源码逐行核对。

---

## 一、总览矩阵

| 原生 `SOAv2` 默认丢弃/简化的元素 | `std → taiko` | `std → catch (CTB)` | `std → mania` | `--keep-converts` 处理 |
|---|:---:|:---:|:---:|---|
| `hitSound`（`Whistle=2`, `Finish=4`, `Clap=8`） | **必需**（决定红蓝音符与大音符） | 不需要 | **必需**（`Mirror`/`Gathered`/`p2=1`/特殊轨/8K 短转盘 RNG） | 保存 `hs & 14`（3-bit，每物件 1 nibble） |
| 滑条 `edgeSounds`（`NodeSamples`） | **必需**（短滑条拆击打时循环取样） | 不需要 | **必需**（`StartTime` 双押判定与 `ignoreHead`） | `sl_esf` 1-bit + 差异滑条存 `(slides+1)` 个 3-bit nibble |
| `KiaiMode`（含仅改 kiai 的绿线） | **必需**（传递至 `EffectControlPoint` 并影响 legacy 计分） | 不需要 | **必需**（影响 `LowProbability` 多押概率与双押判定） | TimingPoints 保留 `kiai != lastKiai` 并在 `tp_f` 存 bit 3 |
| `Breaks`（`[Events]` 休息段） | **计分模拟必需**（`drainLength`） | **计分模拟必需**（`drainLength`） | **必需**（`ConversionDifficulty` 扣减 `TotalBreakTime`） | 完整保存 `brk` 列（delta 编码） |
| 滑条长度 `exact_f64`（vs `snap_1e4`） | **必需**（`1e-2~1e-6` 浮点敏感） | **必需**（影响 Tick/TinyDroplet 与 RNG 级联） | **必需**（`EndTime` 整毫秒边界翻分支） | 禁用 `snap_1e4`，按 IEEE-754 位级精确 `double` 存储 |
| `SliderMultiplier` / `SliderTickRate` 精度 | **必需**（`double`） | **必需**（`double`） | **必需**（`double`） | `hdr` 中改用 8B `double`（而非 4B `float`） |
| `L` 滑条共线中间控制点 | 不影响 | **可能影响**（`SliderPath` 浮点累加顺序） | 理论上可能影响距离累加 | `keep_converts` 下跳过 `L` 共线点移除 |
| 绿线 SV 钳位区间 | **必需** `[-10000, -10]` | `[-1000, -10]` | **必需** `[-10000, -10]` | 所有模式统一用 `[-10000, -10]` 去重，且保留原 `double` 位模式 |
| `BeatmapVersion` (`<5`, `<8`) | **必需**（`<8` 转换逻辑不同） | **必需**（`<8` 影响 `TickDistanceMultiplier`） | **必需**（`<5` `+24ms` 偏移） | 默认已保留 1B `ver`（原始 `.osu` 时间戳） |
| `NewCombo` / `ComboOffset` | 不需要（自定义规则集 Sentakki / Rush 需要 `NewCombo`） | 仅影响水果颜色 | 不需要 | `--keep-converts` 下保存 1-bit `nc` 列（mode 0/1/2）；`ComboOffset` 仍丢弃 |
| `hitSample` / `edgeSets` / `SampleSet` / `Volume` | 不需要 | 不需要 | 不需要 | 继续丢弃 |
| `LegacyConvertedY`（圆圈 `y`） | 不需要 | 仅编辑器使用（`CatchSelectionHandler`） | `mode 0` 本身用到 `y` 计算距离 | `mode 0` 已保留精确 `(x, y)` |
| `[Metadata]`（除 `Tags` 中的 `crafted`） / `[Editor]` / `[Colours]` / Storyboard | Rush 需 `Tags` 含独立词 `crafted`（忽略大小写） | 同左 | 同左 | `hdr` flags bit 7 始终保留 `IsRushCrafted`（0 字节开销）；其余继续丢弃 |

---

## 二、Taiko 转换（`mode 0 → 1`）

参考源码：`TaikoBeatmapConverter.cs`、`Hit.cs`、`TaikoStrongableHitObject.cs`、`DrumRoll.cs`、`TaikoLegacyScoreSimulator.cs`、`LegacyRulesetExtensions.cs`。

1. **`hitSound` 决定音色与大小**：
   - `Hit.cs` 第 53 行：`Whistle (2) | Clap (8)` → 蓝音符（Rim/Kat），否则红音符（Centre/Don）。
   - `TaikoStrongableHitObject.cs` 第 66 行：`Finish (4)` → 大音符（Strong/Big）。
   - `Normal (1)` 完全无用，故只存 `hitSound & 14`（3-bit）。

2. **滑条 `edgeSounds`（`NodeSamples`）**：
   - `TaikoBeatmapConverter.cs` 第 112–132 行：当短滑条被判定为拆成一串 `Hit`（`shouldConvertSliderToHits == true`）时，每个音符按 `allSamples[i % allSamples.Count]` 循环取自 `curveData.NodeSamples`；若 `.osu` 原文缺失 `edgeSounds`，`PopulateNodeSamples()` 会回退复制物件自身的 `Samples`（因此只需记录 `edgeSounds` 与 `hitSound & 14` 是否存在差异）。

3. **滑条距离与 `beatLength` 的极高浮点敏感性**：
   - `TaikoBeatmapConverter.cs` 第 180–182 行明确警告：
     > *DO NOT CHANGE OR REFACTOR ANYTHING IN HERE... Rounding cannot be used as an alternative since the error deltas have been observed to be between 1e-2 and 1e-6.*
   - `LegacyRulesetExtensions.GetPrecisionAdjustedBeatLength`：
     - 先将 `-sliderVelocityAsBeatLength` 强转为 **`float`** 再除以 `100.0`；
     - **`taiko` 与 `mania` 钳位在 `[10, 10000]`（SV `0.01×–10×`）**，而 `osu` 与 `fruits` 钳位在 `[10, 1000]`（SV `0.1×–10×`）。因此不能用 `mode 0` 的 `[-1000, -10]` 规则裁剪或合并绿线。

4. **`BeatmapVersion`**：
   - `TaikoBeatmapConverter.cs` 第 216–217 行：`BeatmapVersion >= 8` 时拆击打的 `tickSpacing` 使用未调速的 `timingPoint.BeatLength`，`< 8` 时使用调速后的 `beatLength`。
   - `LegacyBeatmapDecoder.cs` 第 30–75 行：`FormatVersion < 5` 时统一加 `+24 ms` 偏移。

5. **`KiaiMode` 与绿线 SV**：
   - `TaikoBeatmapConverter.cs` 第 57–78 行：后处理会把 `mode 0` 每个滑条的 SV 变化转成 `EffectControlPoint.ScrollSpeed`，同时继承 `currentEffectPoint.KiaiMode`。
   - `TaikoLegacyScoreSimulator.cs` 第 177、195、200 行：读取 `KiaiMode` 计算 legacy 分数加成。

6. **`Breaks`（仅 legacy 计分模拟）**：
   - `TaikoLegacyScoreSimulator.cs` 第 65–66 行：用 `baseBeatmap.Breaks` 计算 `drainLength`，进而影响 `CalculateDifficultyPeppyStars`。

---

## 三、Catch / CTB 转换（`mode 0 → 2`）

参考源码：`CatchBeatmapConverter.cs`、`CatchBeatmapProcessor.cs`、`JuiceStream.cs`、`BananaShower.cs`、`CatchLegacyScoreSimulator.cs`。

1. **硬编码 PRNG（`LegacyRandom(1337)`）引发级联依赖**：
   - `CatchBeatmapProcessor.cs` 第 16、64–114 行：整张谱面共享同一个 `new LegacyRandom(1337)`：
     - `TinyDroplet.XOffset` 消耗 `rng.Next(-20, 20)`；
     - 普通 `Droplet` 消耗 1 次 `rng.Next()`（旋转）；
     - 每个 `Banana` 消耗 1 次 `rng.NextDouble()`（`XOffset`）+ 3 次 `rng.Next()`；
     - 开启 HR 时，`positionDiff == 0` 触发 `applyRandomOffset`，消耗 `rng.NextBool()` + `rng.Next(0, maxOffset)`。
   - **只要任意一条 `JuiceStream` 或 `BananaShower` 少/多 1 个 tick/tiny droplet，后续全部随机偏移都会整体错位！**

2. **精确 2D 滑条路径与 `double` 精度**：
   - `JuiceStream.cs` 第 64–73、86–138 行：`Velocity = 100 * SliderMultiplier / GetPrecisionAdjustedBeatLength(..., "fruits")`（`fruits` 钳位 `[10, 1000]`），`TickDistance = Velocity * timingPoint.BeatLength / SliderTickRate * TickDistanceMultiplier`。
   - `Droplet` / `TinyDroplet` / `Repeat` 的横坐标由 2D 路径弧长参数化 `Path.PositionAt(progress).X` 决定；`snap_1e4` 会改变 `Path.Distance` 从而改变 tick 数量与 `TinyDroplet` 间距。
   - `CatchBeatmapProcessor.cs` 第 93 行：计算 HR 偏移时 `lastPosition` 取自 `juiceStream.OriginalX + juiceStream.Path.ControlPoints[^1].Position.X`（最后一个控制点的 X）。`keep_converts` 跳过 `L` 共线点移除，保证 `ControlPoints` 与 `Distance` 与原文完全一致。

3. **`BeatmapVersion < 8`**：
   - `CatchBeatmapConverter.cs` 第 48 行：`BeatmapVersion < 8` 时设置 `TickDistanceMultiplier = 1f / DifficultyPointAt(StartTime).SliderVelocity`，直接改变 tick 数量与 hyperdash 判定。

4. **`Breaks`（仅 legacy 计分模拟）**：
   - `CatchLegacyScoreSimulator.cs` 第 62–63 行：用 `baseBeatmap.Breaks` 计算 `drainLength`。

5. **CTB 转换不依赖的元素**：
   - `hitSound`、`edgeSounds`、`KiaiMode`、`SampleSet/Volume`、`StackLeniency`、`NewCombo/ComboOffset`（仅影响水果视觉颜色）、圆圈自身的 `y`（`LegacyConvertedY` 仅用于编辑器）。

---

## 四、Mania 转换（`mode 0 → 3`）

参考源码：`ManiaBeatmapConverter.cs`、`LegacyPatternGenerator.cs`、`HitCirclePatternGenerator.cs`、`SliderPatternGenerator.cs`、`SpinnerPatternGenerator.cs`。

1. **确定性 PRNG 种子**：
   - `ManiaBeatmapConverter.cs` 第 64 行：
     ```csharp
     int seed = (int)MathF.Round(DR + CS) * 20
              + (int)(OD * 41.2)
              + (int)MathF.Round(AR);
     Random = new LegacyRandom(seed);
     ```
   - 无需存储随机数流，只要以下分支输入完全一致即可 100% 复现转换结果。

2. **`hitSound` 与滑条 `edgeSounds`**：
   - `HitCirclePatternGenerator.cs` 第 86–89、271、371 行：`Finish` → `Mirror`（多调用 `Random.NextDouble()`），`Clap` → `Gathered` 且强制 `p2 = 1`，`Clap+Finish` → 额外加特殊轨音符。
   - `SliderPatternGenerator.cs` 第 369–375、451 行：`isDoubleSample` 检查物件本身与 `StartTime` 处 `NodeSamples`；`ignoreHead` 检查 `Whistle|Finish|Clap`。
   - `SpinnerPatternGenerator.cs` 第 46 行：8K 且时长 `< 1000 ms` 且带 `Finish` 时直接放在 `0` 轨，**不消耗 RNG**；否则调用 `getRandomColumn()`。

3. **`KiaiMode`**：
   - `HitCirclePatternGenerator.cs` 第 77 行、`SliderPatternGenerator.cs` 第 35–36 行：决定是否置位 `PatternType.LowProbability`，影响多押概率与 `isDoubleSample`。

4. **`TotalBreakTime`（来自 `Breaks`）**：
   - `LegacyPatternGenerator.cs` 第 101–108 行：`drainTime` 减去 `Beatmap.TotalBreakTime`，直接决定 `ConversionDifficulty`（阈值 `2 / 2.5 / 3 / 4 / 6.5`）。

5. **滑条 `EndTime` / `SegmentDuration` 浮点精度与 SV 钳位**：
   - `SliderPatternGenerator.cs` 第 48、58–60 行：调用 `"mania"` 钳位 `[10, 10000]` 的 `GetPrecisionAdjustedBeatLength`，并用 `(int)Math.Floor(StartTime + distance * beatLength * SpanCount * 0.01 / SliderMultiplier)` 切分 `SegmentDuration`（阈值 `90 / 110 / 120 / 160 / 200 / 400 ms`）。

6. **坐标 `(x, y)`**：
   - `HitCirclePatternGenerator.cs` 第 39 行使用 `positionSeparation < 20`（依赖 `x` 和 `y`）；`GetColumn(x)` 决定初始列号。

---

## 五、小结：`--keep-converts` 额外开销与保证

`--keep-converts` 通过以下 5 个最小增量完全覆盖上述全部三种跨模式转换依赖：
1. 强制 `exact_f64`（禁用 `snap_1e4`）；`SM`/`ST` 存 `double`；`tp.BeatLength` 仅在位级完全一致（`DoubleToInt64Bits`）时才用有理数简写，否则存原始 8B `double`。
2. 跳过 `mode 0` 的 `L` 滑条共线点移除。
3. TimingPoints 使用宽钳位 `[-10000, -10]`，并保留所有 `kiai != lastKiai` 变化点（`tp_f` bit 3）。
4. 保存 `brk` 列（完整 `Breaks` 数组，同时覆盖 `TotalBreakTime` 与 `LegacyScoreSimulator` 的 `drainLength`）。
5. 为 `mode 0` 保存 `hs` 列（`hitSound & 14`，每物件 1 nibble）和滑条 `sl_esf` / `sl_es` 列（仅当 `edgeSounds & 14` 与 `[hs & 14] * (slides + 1)` 不同时存 3-bit nibble）。

> 仍需注意：如果原始 `.osu` 在同一个时间戳上连续写了两条同类型 TimingPoint 或依赖自定义 `SampleBank` 文件名，上述规则只保证**判定/转换/计分语义等价**（不保留音频采样名与故事板）。
