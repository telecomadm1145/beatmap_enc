# Single-item compression benchmark / 独立编解码对照

Windows x64 · Intel Core Ultra 7 255HX · .NET 10.0.12 Release · 1 thread · tiered compilation off

## 500 standard maps / 谱面 · 19,914,688 B

| Codec | Bytes | Ratio | Encode (maps/s) | Decode (maps/s) |
|---|---:|---:|---:|---:|
| DEFLATE | 5,607,421 | 3.55× | 2,570 | 2,289 |
| Brotli 6 | 5,192,678 | 3.84× | 765 | 2,072 |
| Zstd 15 | 4,950,833 | 4.02× | 252 | 2,383 |
| XZ / LZMA2 | 4,547,040 | 4.38× | 114 | 1,331 |
| beatmap_enc | 1,567,753 | 12.70× | 1,032 | 2,131 |

## 40 standard replays / 回放 · 332,143 frames · 6,643,060 B

[Original .osr and RPF9 throughput on these 40 replays / 同批 .osr 与 RPF9 吞吐实测](../Osr/README.md)

| Codec | Bytes | Ratio | Encode (frames/s) | Decode (frames/s) |
|---|---:|---:|---:|---:|
| DEFLATE | 2,690,238 | 2.47× | 3,524,438 | 24,637,861 |
| Brotli 6 | 2,401,531 | 2.77× | 1,895,988 | 15,896,573 |
| Zstd 15 | 2,511,538 | 2.65× | 534,831 | 33,757,801 |
| XZ / LZMA2 | 1,872,372 | 3.55× | 228,965 | 5,790,801 |
| beatmap_enc | 511,824 | 12.98× | 341,343 | 769,523 |

## Measurement / 测量口径

- Maps start as .osu bytes. BeatmapArchive includes OsuParser.Parse on encode, Zstd 15 and keepConverts. General codecs restore the original bytes, then parse on decode. BeatmapCodec.Verify checks gameplay, not byte fidelity. Outputs are gameplay objects of different types.
- 谱面从原始字节开始。专用编码计入解析，保留玩法和转换信息，解码返回 DecodedBeatmap。通用方案逐字节还原后再解析为 ParsedBeatmap。两者保留信息量不同。
- Replay input is mode u8, seed u32 LE and 20-byte frames. Generic inputs are prepacked in memory. RPF9 starts from ReplayData with the embedded h64 model. All paths end at ReplayData and pass BitEquals. No .osr text conversion or LZMA envelope is involved.
- 回放通用方案输入已打包的二进制帧，专用方案直接使用帧对象。解码均生成 ReplayData。XZ 采用 LZMA2，不代表 .osr 原生 LZMA。压缩比为输入总字节数除以输出总字节数，未计共享模型和先验。
- .NET DeflateStream Optimal, Brotli quality 6 window 22, ZstdSharp.Port 0.8.6 level 15, liblzma 5.8.3 XZ preset 6 CRC32. Brotli and XZ include a four-byte size prefix. One setting per implementation, no level sweep.
- Warm up 20 maps or 3 replays per codec. Three passes in forward, reverse, forward order. Each pass encodes once and decodes three times. Rates use median batch time across passes. Input loading, explicit verification and SHA-256 are outside timing. [Raw results](results.txt) list pass, codec, bytes, encode ms, mean decode ms and concatenated output digest.
- 各压缩器预热后按正序、逆序、正序测三轮。每轮编码一次，解码三次取平均，再跨轮取中位数。计时不含磁盘、额外校验及摘要计算。图中纵轴均为对数，回放横轴也为对数。

## Reproduce / 复测

Run from the repository root with your own [local samples](../e2e.md) and a matching native liblzma. The samples are private. The ZIP entry order affects map selection. frames.bin repeats little-endian int32 frame byte count, uint32 seed, then that many bytes of mode 0 records (float64 time, float32 x and y, uint32 keys).

```powershell
$env:DOTNET_TieredCompilation = '0'
dotnet run -c Release --project benchmarks/Compare -- maps.zip frames.bin C:\path\to\liblzma-5.dll
```
