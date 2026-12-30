using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// P1-3 監督分割評估升級回歸測試（純 CPU）：
/// 1. 已知合成標注與機率圖，手算比對圖級混淆矩陣、像素級 IoU／Dice（含 ignore 排除）與目標級配對。
/// 2. PR 曲線與 19 點閾值掃描、AP、最佳 F1 建議閾值；空資料與全 OK 不產生 NaN。
/// 3. 誤判與低信心分類，以及「加入訓練集」去重與持久化。
/// 4. 端到端：真實 CPU 訓練與推理後，透過 SegmentationEvaluationEngine 驗證三層指標、PR 曲線與誤判清單。
/// </summary>
public sealed class SegmentationEvaluationUpgradeTests
{
    private const int W = 10;
    private const int H = 10;

    /// <summary>建立 2 類機率圖：前景機率由 fg 提供，背景機率＝1－前景。</summary>
    private static ProbabilityMap Map(Func<int, int, float> fg)
    {
        var map = new ProbabilityMap { Width = W, Height = H, NumClasses = 2, Scores = new float[2 * W * H] };
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                float v = fg(x, y);
                map.Scores[y * W + x] = 0.01f; // 背景分數固定很低，讓前景是否保留由像素閾值決定
                map.Scores[W * H + y * W + x] = v;
            }
        }

        return map;
    }

    private static bool InRect(int x, int y, int x0, int y0, int x1, int y1) => x >= x0 && x <= x1 && y >= y0 && y <= y1;

    private static ushort[] Mask(Func<int, int, bool> on)
    {
        var m = new ushort[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                if (on(x, y)) m[y * W + x] = 1;
        return m;
    }

    private static EvaluationImageSample Sample(string id, ushort[] gt, ProbabilityMap? map, byte[]? ignore = null, bool inTrain = false) => new()
    {
        ImageId = id,
        FileName = id + ".png",
        Width = W,
        Height = H,
        GroundTruth = gt,
        Ignore = ignore,
        Probability = map,
        InTrainSet = inTrain
    };

    private static SegmentationInferConfig Infer(double pixel = 0.5) => new()
    {
        PixelThreshold = pixel,
        RegionThreshold = 0,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false
    };

    /// <summary>
    /// 四張合成影像：
    /// A（TP）：GT 為 (1,1)-(3,3) 共 9 像素；預測同位置 9 像素，分數 0.9。
    /// B（FN）：GT 為 (6,6)-(7,7) 共 4 像素；預測分數 0.3，低於 0.5 → 無預測。
    /// C（FP）：GT 全 OK；預測 (0,8)-(1,9) 共 4 像素，分數 0.8。
    /// D（TN）：GT 全 OK；預測分數 0.1。
    /// </summary>
    private static List<EvaluationImageSample> FourCases()
    {
        var a = Sample("A", Mask((x, y) => InRect(x, y, 1, 1, 3, 3)), Map((x, y) => InRect(x, y, 1, 1, 3, 3) ? 0.9f : 0.05f));
        var b = Sample("B", Mask((x, y) => InRect(x, y, 6, 6, 7, 7)), Map((x, y) => InRect(x, y, 6, 6, 7, 7) ? 0.3f : 0.05f));
        var c = Sample("C", Mask((x, y) => false), Map((x, y) => InRect(x, y, 0, 8, 1, 9) ? 0.8f : 0.05f));
        var d = Sample("D", Mask((x, y) => false), Map((x, y) => 0.1f));
        return [a, b, c, d];
    }

    [Fact]
    public void ThreeLevelMetrics_MatchHandComputedValues()
    {
        var result = SegmentationEvaluationEngine.EvaluateDetailed(FourCases(), Infer());
        Assert.True(result.HasData, result.Message);
        Assert.Equal(4, result.EvaluatedImages);

        // 圖級：TP=1（A）、FN=1（B）、FP=1（C）、TN=1（D）
        var im = result.ImageLevel;
        Assert.Equal(1, im.TruePositive);
        Assert.Equal(1, im.FalsePositive);
        Assert.Equal(1, im.TrueNegative);
        Assert.Equal(1, im.FalseNegative);
        Assert.Equal(0.5, im.Precision, 6);
        Assert.Equal(0.5, im.Recall, 6);
        Assert.Equal(0.5, im.F1, 6);
        Assert.Equal(0.5, im.MissRate, 6);
        Assert.Equal(0.5, im.OverkillRate, 6);

        // 像素級：TP=9（A）、FN=4（B）、FP=4（C）；IoU=9/17，Dice=18/26
        var px = result.PixelLevel;
        Assert.Equal(9, px.TruePositive);
        Assert.Equal(4, px.FalsePositive);
        Assert.Equal(4, px.FalseNegative);
        Assert.Equal(9.0 / 17.0, px.IoU, 6);
        Assert.Equal(18.0 / 26.0, px.Dice, 6);
        Assert.Equal(9.0 / 13.0, px.Precision, 6);
        Assert.Equal(9.0 / 13.0, px.Recall, 6);

        // 目標級：真實目標 2（A、B），檢出 1（A），漏檢 1（B），預測目標 2（A、C），誤報 1（C）
        var ob = result.ObjectLevel;
        Assert.Equal(2, ob.GroundTruthObjects);
        Assert.Equal(2, ob.PredictedObjects);
        Assert.Equal(1, ob.DetectedObjects);
        Assert.Equal(1, ob.MissedObjects);
        Assert.Equal(1, ob.FalseAlarmObjects);
        Assert.Equal(0.5, ob.Recall, 6);
        Assert.Equal(0.5, ob.Precision, 6);
    }

    [Fact]
    public void PixelMetrics_ExcludeIgnorePixels_AndObjectMatchingUsesOverlap()
    {
        // GT：(1,1)-(3,3) 9 像素，其中 (3,3) 設為 ignore → 有效 GT 8 像素。
        // 預測：(2,2)-(4,4) 9 像素，其中 (3,3) 被 ignore → 有效預測 8 像素；交集 (2,2)-(3,3) 去掉 (3,3) ＝ 3 像素。
        // TP=3、FP=5、FN=5 → IoU=3/13、Dice=6/16。
        var gt = Mask((x, y) => InRect(x, y, 1, 1, 3, 3));
        var ignore = new byte[W * H];
        ignore[3 * W + 3] = 1;
        var map = Map((x, y) => InRect(x, y, 2, 2, 4, 4) ? 0.9f : 0.02f);
        var result = SegmentationEvaluationEngine.EvaluateDetailed([Sample("I", gt, map, ignore)], Infer());
        Assert.True(result.HasData);
        var px = result.PixelLevel;
        Assert.Equal(3, px.TruePositive);
        Assert.Equal(5, px.FalsePositive);
        Assert.Equal(5, px.FalseNegative);
        Assert.Equal(1, px.IgnoredPixels);
        Assert.True(Math.Abs(3.0 / 13.0 - px.IoU) < 1e-6);
        Assert.True(Math.Abs(6.0 / 16.0 - px.Dice) < 1e-6);
        Assert.Equal(1, result.ObjectLevel.GroundTruthObjects);
        Assert.Equal(1, result.ObjectLevel.DetectedObjects);

        // 目標級：GT 兩個分離目標 (0,0)-(1,1)、(7,7)-(8,8)；預測只有 (0,0)-(1,1) 與一個誤報 (4,4)-(4,5)。
        var gt2 = Mask((x, y) => InRect(x, y, 0, 0, 1, 1) || InRect(x, y, 7, 7, 8, 8));
        var map2 = Map((x, y) => InRect(x, y, 0, 0, 1, 1) || InRect(x, y, 4, 4, 4, 5) ? 0.95f : 0.01f);
        var r2 = SegmentationEvaluationEngine.EvaluateDetailed([Sample("O", gt2, map2)], Infer());
        Assert.Equal(2, r2.ObjectLevel.GroundTruthObjects);
        Assert.Equal(2, r2.ObjectLevel.PredictedObjects);
        Assert.Equal(1, r2.ObjectLevel.DetectedObjects);
        Assert.Equal(1, r2.ObjectLevel.MissedObjects);
        Assert.Equal(1, r2.ObjectLevel.FalseAlarmObjects);
        Assert.Equal(0.5, r2.ObjectLevel.Recall, 6);
        var row = Assert.Single(r2.Cases);
        Assert.Equal(1, row.DetectedObjects);
        Assert.Equal(2, row.GroundTruthObjects);
    }

    [Fact]
    public void PrCurve_Scans19RealThresholds_AndSuggestsBestF1()
    {
        var curve = SegmentationEvaluationEngine.EvaluateDetailed(FourCases(), Infer()).PrCurve;
        Assert.True(curve.HasData);
        Assert.Equal(19, curve.Points.Count);
        Assert.Equal(0.05, curve.Points[0].Threshold, 6);
        Assert.Equal(0.95, curve.Points[^1].Threshold, 6);
        for (int i = 1; i < curve.Points.Count; i++)
            Assert.Equal(0.05, curve.Points[i].Threshold - curve.Points[i - 1].Threshold, 6);

        // 閾值 0.05：B 的 0.3 也會被檢出，但背景 0.05 不會（需 ≥ 閾值且類別為前景；背景分數 0.95）。
        // A、B 皆 NG 且被檢出 → TP=2、FN=0；C 誤報 → FP=1；D 最高 0.1 ≥ 0.05 → D 也誤報 → FP=2、TN=0。
        var p05 = curve.Points[0];
        Assert.Equal(2, p05.TruePositive);
        Assert.Equal(0, p05.FalseNegative);
        Assert.Equal(2, p05.FalsePositive);
        Assert.Equal(0, p05.TrueNegative);

        // 閾值 0.50：與手算一致 TP=1、FN=1、FP=1、TN=1。
        var p50 = curve.Points.Single(p => Math.Abs(p.Threshold - 0.5) < 1e-9);
        Assert.Equal(1, p50.TruePositive);
        Assert.Equal(1, p50.FalseNegative);
        Assert.Equal(1, p50.FalsePositive);
        Assert.Equal(1, p50.TrueNegative);

        // 閾值 0.95：所有前景分數皆 < 0.95 → 全部預測 OK → TP=0、FN=2、FP=0、TN=2。
        var p95 = curve.Points[^1];
        Assert.Equal(0, p95.TruePositive);
        Assert.Equal(2, p95.FalseNegative);
        Assert.Equal(0, p95.FalsePositive);
        Assert.Equal(2, p95.TrueNegative);
        Assert.Equal(0, p95.Recall, 6);

        // 召回率隨閾值提高不會上升；精確率在此資料上不會下降。
        for (int i = 1; i < curve.Points.Count; i++)
        {
            Assert.True(curve.Points[i].Recall <= curve.Points[i - 1].Recall + 1e-9);
        }
        // 精確率不一定逐點單調（漏掉低分 NG 時會下降），但整體趨勢應上升：最高閾值端仍有預測 NG 的精確率不低於最低閾值。
        var withPrediction = curve.Points.Where(q => q.TruePositive + q.FalsePositive > 0).ToList();
        Assert.True(withPrediction[^1].Precision >= withPrediction[0].Precision - 1e-9);

        Assert.InRange(curve.AveragePrecision, 0, 1);
        Assert.True(curve.AveragePrecision > 0);

        // 手算 AP：依召回率排序梯形積分，逐點與引擎結果比對。
        var ordered = curve.Points.OrderBy(p => p.Recall).ThenBy(p => p.Precision).ToList();
        double ap = 0;
        for (int i = 1; i < ordered.Count; i++)
            ap += (ordered[i].Recall - ordered[i - 1].Recall) * (ordered[i].Precision + ordered[i - 1].Precision) / 2;
        Assert.True(Math.Abs(ap - curve.AveragePrecision) < 1e-6);

        // 最佳 F1 建議閾值必須等於掃描點中 F1 最大者。
        double maxF1 = curve.Points.Max(p => p.F1);
        Assert.NotNull(curve.BestF1Threshold);
        var bestPoint = curve.Points.Single(p => Math.Abs(p.Threshold - curve.BestF1Threshold!.Value) < 1e-9);
        Assert.True(Math.Abs(bestPoint.F1 - maxF1) < 1e-6);
        Assert.True(Math.Abs(curve.BestF1 - maxF1) < 1e-6);

        // 零漏檢：閾值 ≤ 0.30 時 B 的 0.3 可被檢出。取其中過殺率最低者。
        Assert.NotNull(curve.ZeroMissThreshold);
        var zeroCandidates = curve.Points.Where(p => p.FalseNegative == 0).ToList();
        Assert.NotEmpty(zeroCandidates);
        Assert.Equal(zeroCandidates.Min(p => p.OverkillRate), curve.ZeroMissOverkillRate!.Value, 6);
        Assert.Equal(0, curve.Points.Single(p => Math.Abs(p.Threshold - curve.ZeroMissThreshold!.Value) < 1e-9).FalseNegative);
    }

    [Fact]
    public void EmptyAndAllOkData_ReturnFiniteZeros_AndNoDataMessage()
    {
        var empty = SegmentationEvaluationEngine.EvaluateDetailed([], Infer());
        Assert.False(empty.HasData);
        Assert.Contains("尚無評估資料", empty.Message);
        Assert.False(empty.PrCurve.HasData);
        Assert.Empty(empty.PrCurve.Points);

        // 沒有機率圖的影像不算評估資料。
        var noPred = SegmentationEvaluationEngine.EvaluateDetailed([Sample("N", Mask((x, y) => false), null)], Infer());
        Assert.False(noPred.HasData);
        Assert.Equal(1, noPred.ImagesWithoutPrediction);

        // 全 OK：沒有任何 NG。
        var allOk = new List<EvaluationImageSample>
        {
            Sample("K1", Mask((x, y) => false), Map((x, y) => 0.1f)),
            Sample("K2", Mask((x, y) => false), Map((x, y) => InRect(x, y, 2, 2, 3, 3) ? 0.7f : 0.1f))
        };
        var r = SegmentationEvaluationEngine.EvaluateDetailed(allOk, Infer());
        Assert.True(r.HasData);
        foreach (double v in new[]
                 {
                     r.ImageLevel.Precision, r.ImageLevel.Recall, r.ImageLevel.F1, r.ImageLevel.MissRate, r.ImageLevel.OverkillRate,
                     r.PixelLevel.IoU, r.PixelLevel.Dice, r.ObjectLevel.Recall, r.ObjectLevel.Precision, r.PrCurve.AveragePrecision
                 })
            Assert.True(double.IsFinite(v), $"出現非有限值 {v}");
        Assert.Equal(0, r.ImageLevel.TruePositive);
        Assert.Equal(1, r.ImageLevel.FalsePositive);
        Assert.Equal(1, r.ImageLevel.TrueNegative);
        Assert.Equal(0.5, r.ImageLevel.OverkillRate, 6);
        Assert.Equal(0, r.ImageLevel.MissRate, 6);
        Assert.False(r.ImageLevel.RecallAvailable);
        Assert.False(r.PixelLevel.RecallAvailable);
        Assert.Contains("無法計算", PixelMetricCalculator.FormatPercent(r.PixelLevel.RecallAvailable, r.PixelLevel.Recall, r.PixelLevel.RecallUnavailableReason));
        Assert.Equal(19, r.PrCurve.Points.Count);
        Assert.All(r.PrCurve.Points, p =>
        {
            Assert.True(double.IsFinite(p.Precision) && double.IsFinite(p.Recall) && double.IsFinite(p.F1));
            Assert.True(double.IsFinite(p.MissRate) && double.IsFinite(p.OverkillRate));
        });
        Assert.InRange(r.PrCurve.AveragePrecision, 0, 1);
        Assert.Null(r.PrCurve.BestF1Threshold);
        Assert.Null(r.PrCurve.ZeroMissThreshold);
    }

    [Fact]
    public void Cases_AreClassified_AndAddToTrainSetDeduplicatesAndPersists()
    {
        var samples = FourCases();
        // E：正確 NG，但最高前景分數 0.55 落在 0.5 ± 0.12 → 低信心。
        samples.Add(Sample("E", Mask((x, y) => InRect(x, y, 4, 4, 5, 5)), Map((x, y) => InRect(x, y, 4, 4, 5, 5) ? 0.55f : 0.05f)));
        var r = SegmentationEvaluationEngine.EvaluateDetailed(samples, Infer());
        var byId = r.Cases.ToDictionary(c => c.ImageId);
        Assert.Equal(SegmentationEvalCaseKind.CorrectNg, byId["A"].Kind);
        Assert.Equal(SegmentationEvalCaseKind.Miss, byId["B"].Kind);
        Assert.Equal(SegmentationEvalCaseKind.FalseAlarm, byId["C"].Kind);
        Assert.Equal(SegmentationEvalCaseKind.CorrectOk, byId["D"].Kind);
        Assert.Equal(SegmentationEvalCaseKind.LowConfidence, byId["E"].Kind);
        Assert.Equal("漏檢", byId["B"].KindName);
        Assert.Equal("誤報", byId["C"].KindName);
        Assert.Equal("低信心", byId["E"].KindName);
        Assert.Equal(0.3, byId["B"].MaxForegroundScore, 5);
        Assert.Equal(0.8, byId["C"].MaxForegroundScore, 5);
        Assert.True(byId["B"].GroundTruthNg);
        Assert.False(byId["B"].PredictedNg);
        Assert.Equal(0, byId["B"].PixelIoU, 6);
        Assert.Equal(1, byId["A"].PixelIoU, 6);
        Assert.Equal(1, byId["A"].DetectedObjects);

        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("評估加入訓練集");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        string nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var svc = tmp.Session.Training;
        svc.SaveSplit(project.RootPath, new DatasetSplitDocument
        {
            NodeId = nodeId,
            TrainImageIds = ["A"],
            TestImageIds = ["B", "C", "E"]
        });

        var split = svc.LoadSplitOrDefault(project.RootPath, nodeId);
        int added = SegmentationEvaluationEngine.AddImagesToTrainSet(split, ["B", "C", "A", "B", ""]);
        Assert.Equal(2, added);
        svc.SaveSplit(project.RootPath, split);

        var reloaded = svc.LoadSplitOrDefault(project.RootPath, nodeId);
        Assert.Equal(3, reloaded.TrainImageIds.Count);
        Assert.Contains("B", reloaded.TrainImageIds);
        Assert.Contains("C", reloaded.TrainImageIds);
        Assert.DoesNotContain("B", reloaded.TestImageIds);
        Assert.DoesNotContain("C", reloaded.TestImageIds);
        Assert.Contains("E", reloaded.TestImageIds);

        int again = SegmentationEvaluationEngine.AddImagesToTrainSet(reloaded, ["B", "C"]);
        Assert.Equal(0, again);
        Assert.Equal(3, reloaded.TrainImageIds.Count);
    }

    [Fact]
    public void EndToEnd_RealCpuInference_ProducesThreeLevelMetricsPrCurveAndCases()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch)
            return;

        const int w = 64, h = 48;
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("評估升級端到端");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        string nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;

        static (byte[] Rgb, ushort[] Label) Make(int seed, (int X, int Y, int S)? spot)
        {
            var rng = new Random(seed);
            var rgb = new byte[w * h * 3];
            var label = new ushort[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int p = (y * w + x) * 3;
                    int b = 120 + rng.Next(-10, 11);
                    rgb[p] = (byte)b;
                    rgb[p + 1] = (byte)b;
                    rgb[p + 2] = (byte)(b + 4);
                }
            if (spot is { } s)
            {
                for (int y = s.Y; y < s.Y + s.S; y++)
                    for (int x = s.X; x < s.X + s.S; x++)
                    {
                        int p = (y * w + x) * 3;
                        rgb[p] = 200;
                        rgb[p + 1] = 40;
                        rgb[p + 2] = 30;
                        label[y * w + x] = 1;
                    }
            }
            return (rgb, label);
        }

        var spots = new (int X, int Y, int S)[] { (8, 8, 10), (40, 10, 10), (20, 28, 10), (46, 30, 10) };
        var train = new List<SegmentationTrainSample>();
        var images = new List<(string Id, byte[] Rgb, ushort[] Label)>();
        for (int i = 0; i < spots.Length; i++)
        {
            var m = Make(10 + i, spots[i]);
            images.Add(($"ng{i}", m.Rgb, m.Label));
            train.Add(new SegmentationTrainSample { ImageId = $"ng{i}", Width = w, Height = h, Channels = 3, Image = m.Rgb, Label = m.Label, Focus = new byte[w * h], Ignore = new byte[w * h] });
        }
        for (int i = 0; i < 3; i++)
        {
            var m = Make(50 + i, null);
            images.Add(($"ok{i}", m.Rgb, m.Label));
            train.Add(new SegmentationTrainSample { ImageId = $"ok{i}", Width = w, Height = h, Channels = 3, Image = m.Rgb, Label = m.Label, Focus = new byte[w * h], Ignore = new byte[w * h] });
        }

        var cfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = 25,
            BatchSize = 2,
            Seed = 7,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = w,
            CustomInputHeight = h,
            DeviceMode = ComputeDeviceMode.Cpu,
            PreferCuda = false,
            CpuThreads = 2
        };
        var trained = svc.Train(project, nodeId, cfg, train);
        Assert.True(trained.Success, trained.Message);

        var infer = new SegmentationInferConfig { DeviceMode = ComputeDeviceMode.Cpu, PreferCuda = false, CpuThreads = 2, PixelThreshold = 0.5, RegionThreshold = 0.5 };
        var samples = new List<EvaluationImageSample>();
        foreach (var img in images)
        {
            var res = svc.InferImage(project, nodeId, img.Id, img.Rgb, w, h, 3, infer);
            Assert.True(res.Success, res.Message);
            var map = svc.TryLoadPrediction(project.RootPath, nodeId, img.Id);
            Assert.NotNull(map);
            samples.Add(new EvaluationImageSample
            {
                ImageId = img.Id,
                FileName = img.Id + ".png",
                Width = w,
                Height = h,
                GroundTruth = img.Label,
                Ignore = new byte[w * h],
                Probability = map
            });
        }

        var eval = SegmentationEvaluationEngine.EvaluateDetailed(samples, infer);
        Assert.True(eval.HasData, eval.Message);
        Assert.Equal(images.Count, eval.EvaluatedImages);
        Assert.Equal(images.Count, eval.Cases.Count);
        Assert.Equal(images.Count, eval.ImageLevel.Total);
        Assert.Equal(19, eval.PrCurve.Points.Count);
        Assert.InRange(eval.PrCurve.AveragePrecision, 0, 1);
        Assert.True(double.IsFinite(eval.PixelLevel.IoU));
        Assert.Equal(4, eval.ObjectLevel.GroundTruthObjects);

        // 與直接由目前閾值重算的遮罩逐張比對圖級判定，確認評估使用真實推理結果。
        int tp = 0, fn = 0, fp = 0, tn = 0;
        foreach (var s in samples)
        {
            var applied = SegmentationThresholdEngine.Apply(s.Probability!, infer);
            bool gtNg = s.GroundTruth.Any(v => v != 0);
            bool predNg = applied.Mask.Any(v => v != 0);
            if (gtNg && predNg) tp++;
            else if (gtNg) fn++;
            else if (predNg) fp++;
            else tn++;
            var row = eval.Cases.Single(c => c.ImageId == s.ImageId);
            Assert.Equal(gtNg, row.GroundTruthNg);
            Assert.Equal(predNg, row.PredictedNg);
            Assert.InRange(row.MaxForegroundScore, 0, 1);
        }
        Assert.Equal(tp, eval.ImageLevel.TruePositive);
        Assert.Equal(fn, eval.ImageLevel.FalseNegative);
        Assert.Equal(fp, eval.ImageLevel.FalsePositive);
        Assert.Equal(tn, eval.ImageLevel.TrueNegative);

        // 訓練後模型應能把明顯紅色方塊與 OK 圖分開：至少檢出部分 NG。
        Assert.True(eval.ImageLevel.TruePositive >= 1, $"真實模型未檢出任何 NG：TP={tp} FN={fn} FP={fp} TN={tn}");
        Assert.True(eval.PixelLevel.IoU > 0);
        Assert.True(eval.ObjectLevel.DetectedObjects >= 1);
    }
}
