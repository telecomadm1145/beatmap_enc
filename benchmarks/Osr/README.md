# .osr frame throughput / 回放帧流吞吐

40 standard replays · 332,143 frames · Windows x64 · Intel Core Ultra 7 255HX · .NET 10.0.12 Release · SharpCompress 0.50.4

| Frame stream / 帧流 | Bytes | bit/frame ↓ | Encode (frames/s) ↑ | Decode (frames/s) ↑ |
|---|---:|---:|---:|---:|
| Original .osr / 原件 | 1,603,934 | 38.63 | — | 1,779,254 |
| .osr re-encoded / 重新编码 | 1,603,932 | 38.63 | 153,226 | 1,840,846 |
| beatmap_enc · RPF9 h64 | 511,824 | 12.33 | 320,833 | 690,075 |

The same 40 replays as the [five-codec benchmark](../Compare/README.md) were measured again in this paired run. RPF9 used **68.1% fewer bytes** than the original LZMA streams and encoded at **2.09×** the .osr rate. Reading the originals was **2.58×** as fast as decoding RPF9. The two .osr decode time ranges overlap. The [160-replay results](../../docs/RPF9.md) cover a separate sample.

本轮重新测量同批 40 条标准回放。RPF9 比原始 .osr 帧流小 **68.1%**，编码吞吐为 .osr 的 **2.09 倍**。读取原始 .osr 帧流的吞吐为 RPF9 的 **2.58 倍**。原件和重编码件的解码耗时范围重叠，二者的差值按测量波动看待。

## Method / 口径

- The benchmark adapts the standard frame path in g0v0's `LegacyScoreEncoder` and `LegacyScoreDecoder` at `25c74575d1`. Encoding starts at `ReplayData` and includes invariant delta-time text, ASCII conversion and LZMA with a 2 MiB dictionary and 255 fast bytes. Decoding includes the 13-byte LZMA header, decompression, splitting, numeric parsing and construction of `ReplayData`. RPF9 uses the embedded h64 model. Sizes exclude shared model weights.
- 两条路径都从帧对象编码，解码到帧对象。计入 .osr 文本格式化、LZMA 和文本解析，排除文件读写、成绩头尾、谱面偏移、占位帧移除和规则集转换。基准保留原始种子，客户端通常写零并在导入时跳过种子。仅基准项目依赖 SharpCompress。
- All original streams matched the reference frames and seeds bit for bit. Both codecs passed `BitEquals` on all 40 replays. The new .osr payloads matched 39 originals byte for byte. One source ended with a comma after the seed record. Omitting it changed the compressed length by two bytes.
- 原始 40 条帧流都与缓存的模式、种子和帧匹配，含 1 条非零种子。两种方案每轮均逐位校验通过。39 条 .osr 重编码后压缩字节完全相同，另 1 条仅省去种子记录末尾的逗号，压缩后少 2 字节。
- One thread, tiered compilation off, three warm-up replays. Six passes alternate codec order and the two .osr decode orders. Each pass encodes the batch once and reports the mean of three decodes per stream type. Rates use total frames divided by median batch time before rounding. Verification runs outside timing. [Per-pass milliseconds](results.txt).
- 单线程关闭分层编译，预热 3 条。六轮交替安排两种编码器的先后顺序，同时交替读取原件与重编码件。每轮编码一次，解码三次取平均。吞吐量按总帧数除以六轮整批耗时中位数计算，校验不计时。

## Reproduce / 复测

Run from the repository root with a local directory of trusted standard .osr files. The benchmark reads the top-level files in ordinal path order. The measured samples remain private.

```powershell
$env:DOTNET_TieredCompilation = '0'
dotnet run -c Release --project benchmarks/Osr -- C:\path\to\replays
```

Alternatively, pass a file containing repeated little-endian int32 lengths followed by the corresponding original LZMA payloads. An optional second path to [frames.bin](../Compare/README.md#reproduce--复测) checks the matching prefix of the reference set before timing.

也可传入按顺序拼接的原始帧流文件，每条先写小端 int32 长度再写相应的 LZMA 字节。可选的第二个参数为同序的 `frames.bin`，在计时前核对相应条数的帧和种子。
