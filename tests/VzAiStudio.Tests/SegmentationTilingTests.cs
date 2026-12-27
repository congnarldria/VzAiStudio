using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P0-3 監督分割高解析切片訓練＋羽化融合推論回歸測試（全程 CPU-only）。
/// 覆蓋：格網完整覆蓋、羽化融合無接縫、前景切片過採樣、端到端切片訓練與推論、舊專案向下相容，並實測 782×582 耗時。
/// </summary>
[Collection("NativeSeed")]
public sealed class SegmentationTilingTests
{
    private readonly ITestOutputHelper _output;

    public SegmentationTilingTests(ITestOutputHelper output) => _output = output;

    private static SegmentationTileSettings Settings(int w, int h, int overlap, double fgRatio = 0.5, bool enable = true) => new()
    {
        EnableTiling = enable,
        TileWidth = w,
        TileHeight = h,
        TileOverlap = overlap,
        ForegroundTileRatio = fgRatio
    };

    [Theory]
    [InlineData(782, 582, 256, 256, 64)]
    [InlineData(1024, 512, 256, 256, 64)]
    [InlineData(768, 768, 256, 256, 0)]
    [InlineData(800, 600, 256, 128, 32)]
    [InlineData(100, 80, 256, 256, 64)]
    [InlineData(257, 65, 256, 64, 16)]
    [InlineData(1, 1, 64, 64, 8)]
    [InlineData(782, 582, 64, 64, 1000)]
    public void Grid_CoversEveryPixel_WithoutGoingOutOfBounds(int w, int h, int tw, int th, int overlap)
    {
        var settings = Settings(tw, th, overlap);
        var tiles = SegmentationTileEngine.GenerateGrid(w, h, settings);
        Assert.NotEmpty(tiles);
        var cover = new int[w * h];
        foreach (var t in tiles)
        {
            Assert.True(t.X >= 0 && t.Y >= 0 && t.Width > 0 && t.Height > 0, $"切片座標無效：{t}");
            Assert.True(t.Right <= w && t.Bottom <= h, $"切片越界：{t}，原圖 {w}×{h}");
            for (int y = t.Y; y < t.Bottom; y++)
                for (int x = t.X; x < t.Right; x++)
                    cover[y * w + x]++;
        }

        Assert.DoesNotContain(0, cover);
        if (w <= Math.Max(tw, SegmentationTileSettings.MinTileSize) && h <= Math.Max(th, SegmentationTileSettings.MinTileSize) && w <= tw && h <= th)
            Assert.Single(tiles);
        if (w == 782 && h == 582 && tw == 256)
            _output.WriteLine($"782×582 切片 {tw}×{th} 重疊 {overlap}：共 {tiles.Count} 塊，最大覆蓋次數 {cover.Max()}");
    }

    [Fact]
    public void Settings_ClampOverlapBelowHalfTile_AndSizesIntoRange()
    {
        var s = Settings(10, 5000, 9999, 3.0);
        s.Clamp();
        Assert.Equal(SegmentationTileSettings.MinTileSize, s.TileWidth);
        Assert.Equal(SegmentationTileSettings.MaxTileSize, s.TileHeight);
        Assert.True(s.TileOverlap < Math.Min(s.TileWidth, s.TileHeight) / 2);
        Assert.Equal(1.0, s.ForegroundTileRatio);
        var d = new SegmentationTileSettings();
        Assert.False(d.EnableTiling);
        Assert.Equal(256, d.TileWidth);
        Assert.Equal(256, d.TileHeight);
        Assert.Equal(64, d.TileOverlap);
    }

    private static ProbabilityMap MakeMap(int w, int h, Func<int, int, float> fg)
    {
        var m = new ProbabilityMap { Width = w, Height = h, NumClasses = 2, Scores = new float[2 * w * h] };
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float v = fg(x, y);
                m.Scores[y * w + x] = 1f - v;
                m.Scores[w * h + y * w + x] = v;
            }
        }

        return m;
    }

    [Fact]
    public void FeatheredStitch_HasNoSeamJump_AndBeatsHardStitch()
    {
        const int W = 192, H = 96, T = 64, O = 16;
        var settings = Settings(T, T, O);
        var tiles = SegmentationTileEngine.GenerateGrid(W, H, settings);
        Assert.True(tiles.Count > 1);

        // 真實前景機率：平滑水平漸層，加上一個跨越切片接縫的橢圓瑕疵。
        static float Truth(int x, int y)
        {
            float grad = 0.15f + 0.25f * x / (W - 1);
            double dx = (x - 60) / 14.0, dy = (y - 48) / 6.0;
            float blob = (float)(0.55 * Math.Exp(-(dx * dx + dy * dy)));
            return Math.Clamp(grad + blob, 0f, 1f);
        }

        // 模擬每塊切片推論在邊界附近的系統性偏差：偏差量依切片位置不同，硬拼會在接縫產生跳變。
        var preds = new List<(SegmentationTileRect Tile, ProbabilityMap Map)>();
        var hard = new float[W * H];
        int index = 0;
        foreach (var t in tiles)
        {
            float bias = ((index % 3) - 1) * 0.08f;
            var map = MakeMap(t.Width, t.Height, (lx, ly) =>
            {
                float edge = Math.Min(Math.Min(lx, t.Width - 1 - lx), Math.Min(ly, t.Height - 1 - ly));
                float edgeFactor = Math.Clamp(1f - edge / 12f, 0f, 1f);
                return Math.Clamp(Truth(t.X + lx, t.Y + ly) + bias * edgeFactor, 0f, 1f);
            });
            preds.Add((t, map));
            // 硬拼：依序直接覆蓋，重疊區完全採用後一塊切片（含其邊緣偏差），接縫處會出現跳變。
            for (int y = t.Y; y < t.Bottom; y++)
            {
                for (int x = t.X; x < t.Right; x++)
                {
                    {
                        hard[y * W + x] = map.At(1, x - t.X, y - t.Y);
                    }
                }
            }

            index++;
        }

        var stitched = SegmentationTileEngine.Stitch(W, H, 2, preds, O);
        Assert.Equal(W, stitched.Width);
        Assert.Equal(H, stitched.Height);

        double featherErr = 0, hardErr = 0;
        int seamPixels = 0;
        float featherJump = 0, hardJump = 0;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                float f = stitched.At(1, x, y);
                Assert.InRange(f, 0f, 1f);
                Assert.True(Math.Abs(f + stitched.At(0, x, y) - 1f) < 1e-4, "拼接後各類別機率和應維持為 1。");
                // 只統計被兩塊以上切片共同覆蓋的重疊接縫區。
                int coverCount = tiles.Count(t => x >= t.X && x < t.Right && y >= t.Y && y < t.Bottom);
                if (coverCount >= 2)
                {
                    seamPixels++;
                    featherErr += Math.Abs(f - Truth(x, y));
                    hardErr += Math.Abs(hard[y * W + x] - Truth(x, y));
                }
                if (x > 0)
                {
                    featherJump = Math.Max(featherJump, Math.Abs(f - stitched.At(1, x - 1, y)));
                    hardJump = Math.Max(hardJump, Math.Abs(hard[y * W + x] - hard[y * W + x - 1]));
                }
            }
        }

        featherErr /= seamPixels;
        hardErr /= seamPixels;
        _output.WriteLine($"接縫重疊區（{seamPixels} 像素）羽化融合平均誤差 {featherErr:F5}，硬拼平均誤差 {hardErr:F5}；羽化最大相鄰跳變 {featherJump:F5}，硬拼最大相鄰跳變 {hardJump:F5}");
        Assert.True(featherErr < hardErr * 0.6, $"羽化誤差 {featherErr:F5} 應遠低於硬拼 {hardErr:F5}");
        Assert.True(featherJump < hardJump * 0.6, $"羽化跳變 {featherJump:F5} 應遠低於硬拼 {hardJump:F5}");

        // 跨縫瑕疵在拼接後仍是連續的高機率區。
        for (int x = 50; x <= 70; x++)
            Assert.True(stitched.At(1, x, 48) > 0.5f, $"跨縫瑕疵在 x={x} 斷裂：{stitched.At(1, x, 48):F3}");
    }

    [Fact]
    public void FeatherWeights_ArePositiveAtEdges_AndPeakAtCenter()
    {
        var w = SegmentationTileEngine.BuildFeatherWeights(64, 48, 16);
        Assert.All(w, v => Assert.True(v > 0f));
        Assert.True(w[24 * 64 + 32] > w[0]);
        Assert.True(w[0] > 0f);
    }

    private static SegmentationTrainSample MakeLabeled(int w, int h, IEnumerable<(int X, int Y, int W, int H)> defects, bool ignoreDefects = false)
    {
        var label = new ushort[w * h];
        var ignore = new byte[w * h];
        foreach (var d in defects)
        {
            for (int y = d.Y; y < d.Y + d.H; y++)
                for (int x = d.X; x < d.X + d.W; x++)
                {
                    label[y * w + x] = 1;
                    if (ignoreDefects) ignore[y * w + x] = 1;
                }
        }

        return new SegmentationTrainSample
        {
            ImageId = "s",
            Width = w,
            Height = h,
            Channels = 3,
            Image = new byte[w * h * 3],
            Label = label,
            Focus = new byte[w * h],
            Ignore = ignore
        };
    }

    [Fact]
    public void ForegroundOversampling_KeepsAllForegroundTiles_AndThrottlesBackground()
    {
        var sample = MakeLabeled(782, 582, [(400, 300, 4, 3)]);
        var settings = Settings(256, 256, 64, fgRatio: 0.5);
        var grid = SegmentationTileEngine.GenerateGrid(782, 582, settings);
        var fgTiles = grid.Where(t => SegmentationTileEngine.ContainsForeground(sample, t)).ToList();
        Assert.NotEmpty(fgTiles);
        Assert.True(fgTiles.Count < grid.Count);

        var sel = SegmentationTileEngine.SelectTrainingTiles(sample, settings);
        foreach (var t in fgTiles)
            Assert.Contains(t, sel.Tiles);
        Assert.Equal(fgTiles.Count, sel.ForegroundTileCount);
        int bgTotal = grid.Count - fgTiles.Count;
        Assert.True(sel.BackgroundTileCount >= 1, "至少保留部分正常背景切片以降低誤報。");
        Assert.True(sel.BackgroundTileCount < bgTotal, $"背景切片應被節流：保留 {sel.BackgroundTileCount}／{bgTotal}");
        Assert.Equal(sel.Tiles.Count, sel.ForegroundTileCount + sel.BackgroundTileCount);
        _output.WriteLine($"782×582 格網 {grid.Count} 塊：前景切片 {fgTiles.Count} 全保留，背景切片保留 {sel.BackgroundTileCount}／{bgTotal}");

        // 比例 0 不節流。
        var all = SegmentationTileEngine.SelectTrainingTiles(sample, Settings(256, 256, 64, fgRatio: 0));
        Assert.Equal(grid.Count, all.Tiles.Count);

        // 整張 OK 圖仍保留部分背景切片。
        var ok = SegmentationTileEngine.SelectTrainingTiles(MakeLabeled(782, 582, []), settings);
        Assert.Equal(0, ok.ForegroundTileCount);
        Assert.True(ok.BackgroundTileCount >= 1 && ok.BackgroundTileCount < grid.Count);

        // 位於忽略區內的標注不算前景。
        var ignored = SegmentationTileEngine.SelectTrainingTiles(MakeLabeled(782, 582, [(400, 300, 4, 3)], ignoreDefects: true), settings);
        Assert.Equal(0, ignored.ForegroundTileCount);

        // 切片樣本保留標注、忽略與重點學習遮罩的對應。
        var tiledSamples = SegmentationTileEngine.TileSamples([sample], settings, applyForegroundSampling: true);
        Assert.Equal(sel.Tiles.Count, tiledSamples.Count);
        int fgPixelsOriginal = sample.Label.Count(v => v != 0);
        Assert.True(tiledSamples.Sum(s => s.Label.Count(v => v != 0)) >= fgPixelsOriginal);
        Assert.All(tiledSamples, s =>
        {
            Assert.Equal(s.Width * s.Height, s.Label.Length);
            Assert.Equal(s.Width * s.Height, s.Ignore.Length);
            Assert.Equal(s.Width * s.Height * 3, s.Image.Length);
        });
    }

    // ===== 端到端 =====

    private const int EW = 192;
    private const int EH = 128;

    /// <summary>合成圖：灰底雜訊，NG 圖在指定位置放亮色小瑕疵。</summary>
    private static (byte[] Rgb, ushort[] Label) MakeE2e(int seed, (int X, int Y, int W, int H)? defect, int w = EW, int h = EH)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        var label = new ushort[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                int b = 90 + rng.Next(-6, 7);
                bool d = defect is { } r && x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H;
                rgb[p] = (byte)(d ? 225 : b);
                rgb[p + 1] = (byte)(d ? 220 : b);
                rgb[p + 2] = (byte)(d ? 60 : b + 4);
                if (d) label[y * w + x] = 1;
            }
        }

        return (rgb, label);
    }

    private static SegmentationTrainSample E2eSample(string id, int seed, (int X, int Y, int W, int H)? defect)
    {
        var (rgb, label) = MakeE2e(seed, defect);
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = EW,
            Height = EH,
            Channels = 3,
            Image = rgb,
            Label = label,
            Focus = new byte[EW * EH],
            Ignore = new byte[EW * EH]
        };
    }

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return (project, nodeId);
    }

    private static SegmentationTrainConfig E2eConfig(bool tiling) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = 14,
        BatchSize = 4,
        Seed = 2026,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = 64,
        CustomInputHeight = 64,
        DeviceMode = ComputeDeviceMode.Cpu,
        CpuThreads = 4,
        EnableTiling = tiling,
        TileWidth = 64,
        TileHeight = 64,
        TileOverlap = 16,
        ForegroundTileRatio = 0.5
    };

    private static SegmentationInferConfig CpuInfer() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        CpuThreads = 4,
        InferMode = InferMode.FastStart,
        PixelThreshold = 0.5
    };

    [Fact]
    public void EndToEnd_TiledTrainingAndFeatheredInference_DetectsCrossSeamDefect_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        // 切片 64、重疊 16、步距 48：x 起點 0、48、96、128，接縫位於 x=64 附近；瑕疵 x=58..70 橫跨接縫。
        var crossSeam = (X: 58, Y: 56, W: 12, H: 8);
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "切片端到端");
        var train = new List<SegmentationTrainSample>
        {
            E2eSample("ng1", 1, crossSeam),
            E2eSample("ng2", 2, (100, 20, 10, 10)),
            E2eSample("ng3", 3, (30, 90, 9, 7)),
            E2eSample("ng4", 4, (140, 70, 12, 6)),
            E2eSample("ok1", 5, null),
            E2eSample("ok2", 6, null)
        };
        var val = new List<SegmentationTrainSample> { E2eSample("vng", 7, crossSeam), E2eSample("vok", 8, null) };

        var swTrain = Stopwatch.StartNew();
        var res = svc.Train(project, nodeId, E2eConfig(tiling: true), train, validationSamples: val);
        swTrain.Stop();
        Assert.True(res.Success, res.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.True(meta!.EnableTiling);
        Assert.Equal(64, meta.TileWidth);
        Assert.Equal(64, meta.TileHeight);
        Assert.Equal(16, meta.TileOverlap);
        Assert.Equal(0.5, meta.ForegroundTileRatio);
        Assert.True(meta.UseEma);
        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var projectSettings = SegmentationTileEngine.TryLoadProjectSettings(nodeDir);
        Assert.NotNull(projectSettings);
        Assert.True(projectSettings!.EnableTiling);
        Assert.Equal(64, projectSettings.TileWidth);

        var (probeRgb, probeLabel) = MakeE2e(99, crossSeam);
        var swInfer = Stopwatch.StartNew();
        var infer = svc.InferImage(project, nodeId, "probe", probeRgb, EW, EH, 3, CpuInfer(), writeProbCache: false);
        swInfer.Stop();
        Assert.True(infer.Success, infer.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe");
        Assert.NotNull(map);
        Assert.Equal(EW, map!.Width);
        Assert.Equal(EH, map.Height);

        var applied = svc.RecalcFromCache(project.RootPath, nodeId, "probe", CpuInfer());
        int defectPixels = 0, hit = 0, fp = 0, bg = 0;
        for (int i = 0; i < probeLabel.Length; i++)
        {
            bool pred = applied.Mask[i] != 0;
            if (probeLabel[i] != 0) { defectPixels++; if (pred) hit++; }
            else { bg++; if (pred) fp++; }
        }

        double recall = hit / (double)defectPixels;
        _output.WriteLine($"切片訓練 {swTrain.Elapsed.TotalMilliseconds:F0} ms；{EW}×{EH} 切片推論 {swInfer.Elapsed.TotalMilliseconds:F1} ms；跨縫瑕疵像素召回 {recall:P1}（{hit}/{defectPixels}），背景誤報 {fp}/{bg}，區域數 {applied.Regions.Count}");
        Assert.True(recall >= 0.6, $"跨縫瑕疵召回不足：{recall:P1}");
        Assert.True(fp < bg * 0.05, $"背景誤報過多：{fp}/{bg}");
        // 跨縫瑕疵不應被切片邊界切成多段：有效區域應只有一個。
        Assert.Single(applied.Regions);

        // OK 圖不應大量誤報。
        var (okRgb, _) = MakeE2e(123, null);
        Assert.True(svc.InferImage(project, nodeId, "okprobe", okRgb, EW, EH, 3, CpuInfer(), writeProbCache: false).Success);
        var okApplied = svc.RecalcFromCache(project.RootPath, nodeId, "okprobe", CpuInfer());
        int okFp = okApplied.Mask.Count(v => v != 0);
        _output.WriteLine($"OK 圖誤報像素 {okFp}/{EW * EH}");
        Assert.True(okFp < EW * EH * 0.05);

        // .vzmodel 匯出保留 model-meta.json 內的切片設定。
        var exportDir = Path.Combine(tmp.Root, "export-vzmodel");
        new VzAiStudio.Core.Services.ModelExportService().Export(project, nodeId, "segment", "分割", exportDir);
        var exportedMeta = JsonFileStore.Read<ModelMetaDocument>(Path.Combine(exportDir, "model-meta.json"), "匯出模型中繼資料");
        Assert.True(exportedMeta.EnableTiling);
        Assert.Equal(16, exportedMeta.TileOverlap);

        // 782×582 實測：羽化拼接本身與端到端切片推論。
        Measure782(svc, project, nodeId);
    }

    private void Measure782(SegmentationTrainingService svc, OpenProjectState project, string nodeId)
    {
        const int W = 782, H = 582;
        var settings = Settings(256, 256, 64);
        var tiles = SegmentationTileEngine.GenerateGrid(W, H, settings);
        var preds = tiles.Select(t => (t, MakeMap(t.Width, t.Height, (x, y) => (x + y) % 97 / 97f))).ToList();
        SegmentationTileEngine.Stitch(W, H, 2, preds, 64); // 暖身
        var sw = Stopwatch.StartNew();
        const int rounds = 5;
        for (int i = 0; i < rounds; i++)
            SegmentationTileEngine.Stitch(W, H, 2, preds, 64);
        sw.Stop();
        _output.WriteLine($"782×582 羽化拼接（{tiles.Count} 塊 256×256 切片、2 類別）平均 {sw.Elapsed.TotalMilliseconds / rounds:F2} ms");

        var rng = new Random(5);
        var rgb = new byte[W * H * 3];
        for (int i = 0; i < rgb.Length; i++) rgb[i] = (byte)(90 + rng.Next(-6, 7));
        for (int y = 250; y < 256; y++)
            for (int x = 250; x < 262; x++)
            {
                int p = (y * W + x) * 3;
                rgb[p] = 225; rgb[p + 1] = 220; rgb[p + 2] = 60;
            }

        var inferCfg = CpuInfer();
        Assert.True(svc.InferImage(project, nodeId, "big", rgb, W, H, 3, inferCfg, writeProbCache: false).Success); // 暖身（含模型載入）
        var sw2 = Stopwatch.StartNew();
        Assert.True(svc.InferImage(project, nodeId, "big", rgb, W, H, 3, inferCfg, writeProbCache: false).Success);
        sw2.Stop();
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "big");
        Assert.NotNull(map);
        Assert.Equal(W, map!.Width);
        Assert.Equal(H, map.Height);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
        int modelTiles = SegmentationTileEngine.GenerateGrid(W, H, meta.GetTileSettings()).Count;
        _output.WriteLine($"782×582 端到端切片推論（模型切片 {meta.TileWidth}×{meta.TileHeight}、重疊 {meta.TileOverlap}、{modelTiles} 塊、CPU）{sw2.Elapsed.TotalMilliseconds:F1} ms");
    }

    [Fact]
    public void TilingDisabled_LegacyProject_KeepsWholeImagePath_AndOldMetaLoads()
    {
        // 舊 model-meta.json 沒有切片欄位 → 預設關閉。
        var legacy = JsonSerializer.Deserialize<ModelMetaDocument>(
            "{\"format\":\"vzmodel\",\"nodeId\":\"n\",\"architecture\":\"SmallDefect\",\"numClasses\":2,\"inputWidth\":256,\"inputHeight\":256}",
            JsonFileStore.Options);
        Assert.NotNull(legacy);
        Assert.False(legacy!.EnableTiling);
        Assert.Equal(256, legacy.TileWidth);
        Assert.False(new SegmentationTrainConfig().EnableTiling);

        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "切片關閉相容");
        var train = new List<SegmentationTrainSample>
        {
            E2eSample("ng1", 1, (58, 56, 12, 8)),
            E2eSample("ok1", 5, null)
        };
        var res = svc.Train(project, nodeId, E2eConfig(tiling: false), train);
        Assert.True(res.Success, res.Message);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.False(meta!.EnableTiling);
        var settings = SegmentationTileEngine.TryLoadProjectSettings(SegmentationTrainingService.NodeDir(project.RootPath, nodeId));
        Assert.NotNull(settings);
        Assert.False(settings!.EnableTiling);

        var (rgb, _) = MakeE2e(42, (58, 56, 12, 8));
        var infer = svc.InferImage(project, nodeId, "probe", rgb, EW, EH, 3, CpuInfer(), writeProbCache: false);
        Assert.True(infer.Success, infer.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe");
        Assert.NotNull(map);
        Assert.Equal(EW, map!.Width);
        Assert.Equal(EH, map.Height);
        Assert.Equal(2 * EW * EH, map.Scores.Length);
    }
}
