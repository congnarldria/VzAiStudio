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
/// P0-6 銹水 CIE Lab 色度與局部對比前處理、P0-4 前景瑕疵貼紙（Copy-Paste）資料增強回歸測試（全程 CPU-only）。
/// </summary>
[Collection("NativeSeed")]
public sealed class SegmentationRustAndCopyPasteTests
{
    private readonly ITestOutputHelper _output;

    public SegmentationRustAndCopyPasteTests(ITestOutputHelper output) => _output = output;

    // ===== 合成圖 =====

    private const int RW = 320;
    private const int RH = 240;

    /// <summary>
    /// 銹水合成圖：外圈純黑背景；中性灰金屬（含高光）；工件上有淡黃色銹水橢圓。
    /// 銹水亮度與金屬接近，主要差別在色度（偏黃）。
    /// </summary>
    private static (byte[] Rgb, ushort[] Label, bool[] Rust, bool[] Metal, bool[] Black) MakeRust(int seed, bool withRust, int w = RW, int h = RH, (int X, int Y)? rustCenter = null)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        var label = new ushort[w * h];
        var rust = new bool[w * h];
        var metal = new bool[w * h];
        var black = new bool[w * h];
        int cx = rustCenter?.X ?? w / 2 + rng.Next(-20, 21);
        int cy = rustCenter?.Y ?? h / 2 + rng.Next(-15, 16);
        double rx = 26, ry = 18;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                int p = i * 3;
                bool isBlack = x < 30 || y < 24 || x >= w - 30 || y >= h - 24;
                if (isBlack)
                {
                    black[i] = true;
                    continue;
                }

                // 金屬：中性灰，帶緩慢亮度漸層與高光帶。
                int g = 140 + (x * 20 / w) + rng.Next(-3, 4);
                if (Math.Abs(y - h / 3) < 6) g += 70; // 鏡面高光
                g = Math.Clamp(g, 0, 255);
                int r = g, gg = g, b = g;
                double dx = (x - cx) / rx, dy = (y - cy) / ry;
                double d = dx * dx + dy * dy;
                if (withRust && d <= 1.0)
                {
                    // 淡銹水：亮度幾乎不變，略偏黃橘。
                    double k = 1.0 - 0.5 * d;
                    r = Math.Clamp((int)Math.Round(g + 6 * k), 0, 255);
                    gg = Math.Clamp((int)Math.Round(g + 1 * k), 0, 255);
                    b = Math.Clamp((int)Math.Round(g - 22 * k), 0, 255);
                    rust[i] = true;
                    label[i] = 1;
                }
                else
                {
                    metal[i] = true;
                }

                rgb[p] = (byte)r;
                rgb[p + 1] = (byte)gg;
                rgb[p + 2] = (byte)b;
            }
        }

        return (rgb, label, rust, metal, black);
    }

    private static double[] MeanChannels(byte[] img, bool[] mask)
    {
        var sum = new double[3];
        int n = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (!mask[i]) continue;
            n++;
            sum[0] += img[i * 3];
            sum[1] += img[i * 3 + 1];
            sum[2] += img[i * 3 + 2];
        }

        if (n == 0) return sum;
        return sum.Select(v => v / n).ToArray();
    }

    private static double Dist(double[] a, double[] b) =>
        Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2]));

    [Fact]
    public void RustLabChroma_IncreasesRustVsMetalContrast_AndKeepsBlackBackgroundLow()
    {
        var (rgb, _, rust, metal, black) = MakeRust(3, true);
        var original = (byte[])rgb.Clone();
        var same = SegmentationColorPreprocess.Apply(rgb, RW, RH, 3, SegmentationColorPreprocessMode.StandardRgb);
        Assert.Same(rgb, same);

        var enhanced = SegmentationColorPreprocess.Apply(rgb, RW, RH, 3, SegmentationColorPreprocessMode.RustLabChroma);
        Assert.Equal(rgb.Length, enhanced.Length);
        Assert.Equal(original, rgb); // 不修改輸入

        double rgbDist = Dist(MeanChannels(rgb, rust), MeanChannels(rgb, metal));
        double labDist = Dist(MeanChannels(enhanced, rust), MeanChannels(enhanced, metal));
        var rustMean = MeanChannels(enhanced, rust);
        var metalMean = MeanChannels(enhanced, metal);
        _output.WriteLine($"銹水 vs 中性金屬：RGB 三通道距離 {rgbDist:F2}；RustLabChroma 三通道距離 {labDist:F2}（銹水 b* 通道平均 {rustMean[2]:F1}，金屬 {metalMean[2]:F1}）");
        Assert.True(labDist > rgbDist * 1.8, $"色度強化未明顯拉大對比：RGB {rgbDist:F2} → Lab {labDist:F2}");
        Assert.True(rustMean[2] - metalMean[2] > 20, "b* 通道上銹水應明顯高於中性金屬");

        // 純黑背景維持低值。
        int blackMax = 0;
        double blackSum = 0;
        int blackCount = 0;
        for (int i = 0; i < black.Length; i++)
        {
            if (!black[i]) continue;
            for (int c = 0; c < 3; c++)
            {
                blackMax = Math.Max(blackMax, enhanced[i * 3 + c]);
                blackSum += enhanced[i * 3 + c];
                blackCount++;
            }
        }

        _output.WriteLine($"純黑背景輸出最大值 {blackMax}，平均 {blackSum / blackCount:F2}");
        Assert.True(blackMax <= 8, $"純黑背景產生假訊號：最大值 {blackMax}");
    }

    [Fact]
    public void RustLabChroma_Performance_Release_Cpu_Under5Ms()
    {
        foreach (var (w, h) in new[] { (640, 480), (782, 582) })
        {
            var (rgb, _, _, _, _) = MakeRust(7, true, w, h);
            for (int i = 0; i < 5; i++)
                SegmentationColorPreprocess.ApplyRustLabChroma(rgb, w, h, 3);
            var times = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                var sw = Stopwatch.StartNew();
                var o = SegmentationColorPreprocess.ApplyRustLabChroma(rgb, w, h, 3);
                sw.Stop();
                Assert.Equal(w * h * 3, o.Length);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            double median = times[times.Count / 2];
#if DEBUG
            const double limit = 40.0; // Debug 未最佳化，僅作防退化上限；正式門檻以 Release 實測為準。
#else
            const double limit = 5.0;
#endif
            _output.WriteLine($"{w}×{h} RustLabChroma 純 CPU 耗時：中位數 {median:F2} ms，最小 {times[0]:F2} ms，最大 {times[^1]:F2} ms（上限 {limit} ms）");
            Assert.True(median < limit, $"{w}×{h} 前處理耗時 {median:F2} ms 超過 {limit} ms");
        }
    }

    // ===== Copy-Paste =====

    private static SegmentationTrainSample Sample(string id, byte[] rgb, ushort[] label, int w, int h, byte[]? ignore = null) => new()
    {
        ImageId = id,
        Width = w,
        Height = h,
        Channels = 3,
        Image = rgb,
        Label = label,
        Focus = new byte[w * h],
        Ignore = ignore ?? new byte[w * h]
    };

    private static int Luma(byte[] img, int i) => (img[i * 3] * 77 + img[i * 3 + 1] * 150 + img[i * 3 + 2] * 29) >> 8;

    [Fact]
    public void CopyPaste_PastesOnlyOnValidForeground_UpdatesLabels_AndIsReproducible()
    {
        const int w = 200, h = 150;
        var (ngRgb, ngLabel, _, _, _) = MakeRust(1, true, w, h, (100, 75));
        // OK 目標圖：左半純黑背景，右半中性灰工件，另有一塊 ignore 區。
        var okRgb = new byte[w * h * 3];
        var ignore = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (x >= 100)
                {
                    okRgb[i * 3] = 150; okRgb[i * 3 + 1] = 150; okRgb[i * 3 + 2] = 150;
                }

                if (x >= 150 && x < 170 && y >= 20 && y < 40)
                    ignore[i] = 1;
            }
        }

        var train = new List<SegmentationTrainSample>
        {
            Sample("ng1", ngRgb, ngLabel, w, h),
            Sample("ok1", okRgb, new ushort[w * h], w, h, ignore)
        };
        var settings = new DefectCopyPasteSettings { EnableDefectCopyPaste = true, CopyPasteAugmentedCopies = 3, CopyPasteMinForegroundLuma = 20 };
        var a = DefectCopyPasteAugmentor.Augment(train, settings, 1234);
        var b = DefectCopyPasteAugmentor.Augment(train, settings, 1234);
        _output.WriteLine($"貼紙數 {a.StampCount}，合成樣本 {a.GeneratedCount}，貼上次數 {a.PastedStampCount}，黑底貼附像素 {a.PastedOnDarkBackgroundPixels}");
        Assert.Equal(1, a.StampCount);
        Assert.True(a.GeneratedCount >= 3, $"合成樣本不足：{a.GeneratedCount}");
        Assert.Equal(train.Count + a.GeneratedCount, a.Samples.Count);
        Assert.Equal(0, a.PastedOnDarkBackgroundPixels);
        Assert.Equal(0, train[1].Label.Count(v => v != 0)); // 原樣本未被修改
        Assert.Equal(okRgb, train[1].Image);

        int totalPasted = 0;
        int checkedCopies = 0;
        for (int s = train.Count; s < a.Samples.Count; s++)
        {
            var gen = a.Samples[s];
            if (!gen.ImageId.StartsWith("ok1"))
                continue; // 只檢查貼到 OK 目標圖的合成樣本（NG 目標本身已有原始瑕疵）
            checkedCopies++;
            int labeled = 0;
            for (int i = 0; i < w * h; i++)
            {
                bool changed = gen.Image[i * 3] != okRgb[i * 3] || gen.Image[i * 3 + 1] != okRgb[i * 3 + 1] || gen.Image[i * 3 + 2] != okRgb[i * 3 + 2];
                if (changed)
                {
                    Assert.True(Luma(okRgb, i) >= 20, $"貼紙落在純黑背景：像素 {i}");
                    Assert.True(i % w >= 100, $"貼紙落在左半黑底：x={i % w}");
                    Assert.True(ignore[i] == 0, "貼紙落在 ignore 區");
                }

                if (gen.Label[i] != 0)
                {
                    labeled++;
                    Assert.Equal(1, gen.Label[i]);
                    Assert.True(Luma(okRgb, i) >= 20);
                    Assert.True(ignore[i] == 0);
                }
            }

            Assert.True(labeled > 0, "合成樣本標籤未同步更新");
            totalPasted += labeled;
        }

        Assert.True(checkedCopies > 0, "沒有貼到 OK 目標圖的合成樣本");
        _output.WriteLine($"OK 目標合成樣本 {checkedCopies} 張，新增瑕疵標籤像素合計 {totalPasted}");

        // 同種子可重現。
        Assert.Equal(a.Samples.Count, b.Samples.Count);
        for (int s = 0; s < a.Samples.Count; s++)
        {
            Assert.Equal(a.Samples[s].ImageId, b.Samples[s].ImageId);
            Assert.Equal(a.Samples[s].Image, b.Samples[s].Image);
            Assert.Equal(a.Samples[s].Label, b.Samples[s].Label);
        }

        // 預設關閉：原樣回傳。
        var off = DefectCopyPasteAugmentor.Augment(train, new DefectCopyPasteSettings(), 1);
        Assert.Equal(train.Count, off.Samples.Count);
        Assert.False(new SegmentationTrainConfig().EnableDefectCopyPaste);
        Assert.Equal(1, new SegmentationTrainConfig().CopyPasteAugmentedCopies);
        Assert.Equal(20, new SegmentationTrainConfig().CopyPasteMinForegroundLuma);
        var clamp = new SegmentationTrainConfig { CopyPasteAugmentedCopies = 9, CopyPasteMinForegroundLuma = 999 };
        clamp.Clamp();
        Assert.Equal(4, clamp.CopyPasteAugmentedCopies);
        Assert.Equal(128, clamp.CopyPasteMinForegroundLuma);
    }

    [Fact]
    public void CopyPaste_NoNgSamples_OrAllBlackTargets_DoesNotCrash()
    {
        const int w = 120, h = 90;
        var (okRgb, _, _, _, _) = MakeRust(2, false, w, h);
        var onlyOk = new List<SegmentationTrainSample> { Sample("ok1", okRgb, new ushort[w * h], w, h) };
        var r1 = DefectCopyPasteAugmentor.Augment(onlyOk, new DefectCopyPasteSettings { EnableDefectCopyPaste = true }, 5);
        Assert.Single(r1.Samples);
        Assert.Equal(0, r1.StampCount);

        var (ngRgb, ngLabel, _, _, _) = MakeRust(3, true, w, h);
        var black = new byte[w * h * 3];
        var train = new List<SegmentationTrainSample>
        {
            Sample("ng1", ngRgb, ngLabel, w, h),
            Sample("black", black, new ushort[w * h], w, h)
        };
        var r2 = DefectCopyPasteAugmentor.Augment(train, new DefectCopyPasteSettings { EnableDefectCopyPaste = true, CopyPasteAugmentedCopies = 2 }, 5);
        _output.WriteLine($"全黑目標：貼紙 {r2.StampCount}，合成 {r2.GeneratedCount}，黑底貼附 {r2.PastedOnDarkBackgroundPixels}");
        Assert.Equal(0, r2.PastedOnDarkBackgroundPixels);
        foreach (var s in r2.Samples.Where(s => s.ImageId.StartsWith("black")))
        {
            Assert.All(s.Image, v => Assert.Equal(0, v));
            Assert.All(s.Label, v => Assert.Equal(0, v));
        }

        var empty = DefectCopyPasteAugmentor.Augment(new List<SegmentationTrainSample>(), new DefectCopyPasteSettings { EnableDefectCopyPaste = true }, 1);
        Assert.Empty(empty.Samples);
    }

    // ===== 端到端 =====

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

    private static SegmentationTrainSample RustSample(string id, int seed, bool ng)
    {
        var (rgb, label, _, _, _) = MakeRust(seed, ng);
        return Sample(id, rgb, label, RW, RH);
    }

    private static SegmentationInferConfig CpuInfer() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        CpuThreads = 4,
        InferMode = InferMode.FastStart,
        PixelThreshold = 0.5
    };

    private static (double Recall, int Fp, int BlackFp) Score(SegmentationTrainingService svc, OpenProjectState project, string nodeId, string id, ushort[] label, bool[] black)
    {
        var applied = svc.RecalcFromCache(project.RootPath, nodeId, id, CpuInfer());
        int defect = 0, hit = 0, fp = 0, blackFp = 0;
        for (int i = 0; i < label.Length; i++)
        {
            bool pred = applied.Mask[i] != 0;
            if (label[i] != 0) { defect++; if (pred) hit++; }
            else if (pred) { fp++; if (black[i]) blackFp++; }
        }

        return (defect == 0 ? 0 : hit / (double)defect, fp, blackFp);
    }

    [Fact]
    public void EndToEnd_RustLabChroma_WithCopyPaste_TrainsAndDetectsPaleRust_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "銹水色度端到端");
        var train = new List<SegmentationTrainSample>
        {
            RustSample("ng1", 11, true),
            RustSample("ng2", 12, true),
            RustSample("ok1", 13, false),
            RustSample("ok2", 14, false)
        };
        var val = new List<SegmentationTrainSample> { RustSample("vng", 15, true), RustSample("vok", 16, false) };
        var cfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = 40,
            BatchSize = 4,
            Seed = 2026,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = 320,
            CustomInputHeight = 240,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 4,
            ColorPreprocessMode = SegmentationColorPreprocessMode.RustLabChroma,
            EnableDefectCopyPaste = true,
            CopyPasteAugmentedCopies = 1,
            CopyPasteMinForegroundLuma = 20
        };
        var sw = Stopwatch.StartNew();
        var res = svc.Train(project, nodeId, cfg, train, validationSamples: val);
        sw.Stop();
        Assert.True(res.Success, res.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal(SegmentationColorPreprocessMode.RustLabChroma, meta!.ColorPreprocessMode);
        Assert.True(meta.EnableDefectCopyPaste);
        Assert.True(meta.CopyPasteGeneratedCount > 0, "瑕疵貼紙增強沒有產生合成樣本");
        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var savedColor = SegmentationColorPreprocess.TryLoadProjectSettings(nodeDir);
        Assert.NotNull(savedColor);
        Assert.Equal(SegmentationColorPreprocessMode.RustLabChroma, savedColor!.ColorPreprocessMode);
        var savedCp = DefectCopyPasteAugmentor.TryLoadProjectSettings(nodeDir);
        Assert.NotNull(savedCp);
        Assert.True(savedCp!.EnableDefectCopyPaste);
        Assert.Equal(1, savedCp.CopyPasteAugmentedCopies);

        var metaJson = File.ReadAllText(SegmentationTrainingService.MetaPath(project.RootPath, nodeId));
        Assert.Contains("\"colorPreprocessMode\": \"RustLabChroma\"", metaJson);

        var (probeRgb, probeLabel, _, _, probeBlack) = MakeRust(99, true, rustCenter: (190, 100));
        var infer = svc.InferImage(project, nodeId, "probe", probeRgb, RW, RH, 3, CpuInfer(), writeProbCache: false);
        Assert.True(infer.Success, infer.Message);
        var (recall, fp, blackFp) = Score(svc, project, nodeId, "probe", probeLabel, probeBlack);
        {
            var pm = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
            var rr = MakeRust(99, true, rustCenter: (190, 100));
            double sr = 0, sm = 0, sb = 0; int nr = 0, nm = 0, nb = 0;
            for (int i = 0; i < rr.Rust.Length; i++)
            {
                float fg = pm.Scores[RW * RH + i];
                if (rr.Rust[i]) { sr += fg; nr++; } else if (rr.Metal[i]) { sm += fg; nm++; } else if (rr.Black[i]) { sb += fg; nb++; }
            }
            _output.WriteLine($"前景機率平均：銹水 {sr / nr:F3}，金屬 {sm / nm:F3}，黑底 {sb / nb:F3}");
        }
        _output.WriteLine($"銹水色度＋貼紙增強：訓練 {sw.Elapsed.TotalMilliseconds:F0} ms，合成樣本 {meta.CopyPasteGeneratedCount}；淡銹水像素召回 {recall:P1}，背景誤報 {fp}，黑底誤報 {blackFp}");
        Assert.True(recall >= 0.5, $"淡銹水召回不足：{recall:P1}");
        Assert.True(fp < RW * RH * 0.05, $"背景誤報過多：{fp}");
        Assert.Equal(0, blackFp);

        var (okRgb, okLabel, _, _, okBlack) = MakeRust(123, false);
        Assert.True(svc.InferImage(project, nodeId, "okprobe", okRgb, RW, RH, 3, CpuInfer(), writeProbCache: false).Success);
        var ok = Score(svc, project, nodeId, "okprobe", okLabel, okBlack);
        _output.WriteLine($"OK 圖誤報像素 {ok.Fp}（黑底 {ok.BlackFp}）");
        Assert.True(ok.Fp < RW * RH * 0.02, $"OK 圖誤報：{ok.Fp}");

        // 推論對稱性：直接把前處理後的影像餵給「標準 RGB」不會發生在此模型；改以比較同一張圖兩次推論結果一致。
        Assert.True(svc.InferImage(project, nodeId, "probe2", probeRgb, RW, RH, 3, CpuInfer(), writeProbCache: false).Success);
        var m1 = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
        var m2 = svc.TryLoadPrediction(project.RootPath, nodeId, "probe2")!;
        Assert.Equal(m1.Scores, m2.Scores);

        // .vzmodel 匯出自動帶出 ColorPreprocessMode。
        var exportDir = Path.Combine(tmp.Root, "export-vzmodel");
        new VzAiStudio.Core.Services.ModelExportService().Export(project, nodeId, "segment", "分割", exportDir);
        var exportedMeta = JsonFileStore.Read<ModelMetaDocument>(Path.Combine(exportDir, "model-meta.json"), "匯出模型中繼資料");
        Assert.Equal(SegmentationColorPreprocessMode.RustLabChroma, exportedMeta.ColorPreprocessMode);
    }

    [Fact]
    public void EndToEnd_RustLabChroma_CombinedWithTiling_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "銹水切片組合");
        var train = new List<SegmentationTrainSample>
        {
            RustSample("ng1", 21, true),
            RustSample("ng2", 22, true),
            RustSample("ok1", 23, false)
        };
        var cfg = new SegmentationTrainConfig
        {
            Epochs = 6,
            BatchSize = 4,
            Seed = 7,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 4,
            ColorPreprocessMode = SegmentationColorPreprocessMode.RustLabChroma,
            EnableDefectCopyPaste = true,
            CopyPasteAugmentedCopies = 2,
            EnableTiling = true,
            TileWidth = 160,
            TileHeight = 120,
            TileOverlap = 32
        };
        var res = svc.Train(project, nodeId, cfg, train);
        Assert.True(res.Success, res.Message);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
        Assert.True(meta.EnableTiling);
        Assert.Equal(SegmentationColorPreprocessMode.RustLabChroma, meta.ColorPreprocessMode);
        Assert.True(meta.CopyPasteGeneratedCount > 0);
        var (probeRgb, _, _, _, _) = MakeRust(55, true);
        var infer = svc.InferImage(project, nodeId, "probe", probeRgb, RW, RH, 3, CpuInfer(), writeProbCache: false);
        Assert.True(infer.Success, infer.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
        Assert.Equal(RW, map.Width);
        Assert.Equal(RH, map.Height);
        _output.WriteLine($"銹水色度＋貼紙＋切片組合：合成樣本 {meta.CopyPasteGeneratedCount}，推論輸出 {map.Width}×{map.Height}");
    }

    [Fact]
    public void LegacyProject_Defaults_StandardRgb_AndCopyPasteOff()
    {
        var legacy = JsonSerializer.Deserialize<ModelMetaDocument>(
            "{\"format\":\"vzmodel\",\"nodeId\":\"n\",\"architecture\":\"SmallDefect\",\"numClasses\":2,\"inputWidth\":256,\"inputHeight\":256}",
            JsonFileStore.Options);
        Assert.NotNull(legacy);
        Assert.Equal(SegmentationColorPreprocessMode.StandardRgb, legacy!.ColorPreprocessMode);
        Assert.False(legacy.EnableDefectCopyPaste);
        var cfg = new SegmentationTrainConfig();
        Assert.Equal(SegmentationColorPreprocessMode.StandardRgb, cfg.ColorPreprocessMode);

        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "舊版預設相容");
        var train = new List<SegmentationTrainSample> { RustSample("ng1", 31, true), RustSample("ok1", 32, false) };
        var res = svc.Train(project, nodeId, new SegmentationTrainConfig { Epochs = 3, BatchSize = 2, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 4 }, train);
        Assert.True(res.Success, res.Message);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
        Assert.Equal(SegmentationColorPreprocessMode.StandardRgb, meta.ColorPreprocessMode);
        Assert.False(meta.EnableDefectCopyPaste);
        Assert.Equal(0, meta.CopyPasteGeneratedCount);
        var (rgb, _, _, _, _) = MakeRust(77, true);
        Assert.True(svc.InferImage(project, nodeId, "probe", rgb, RW, RH, 3, CpuInfer(), writeProbCache: false).Success);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
        Assert.Equal(RW * RH * 2, map.Scores.Length);
    }
}
