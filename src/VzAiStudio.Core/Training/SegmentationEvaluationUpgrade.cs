using System.Text.Json;

namespace VzAiStudio.Core.Training;

/// <summary>P1-3：誤判與低信心樣本的分類。</summary>
public enum SegmentationEvalCaseKind
{
    /// <summary>漏檢：人工為 NG，推理為 OK。</summary>
    Miss = 0,
    /// <summary>誤報：人工為 OK，推理為 NG。</summary>
    FalseAlarm = 1,
    /// <summary>低信心：判定正確，但最高前景機率落在目前像素閾值 ±0.12 的邊界帶。</summary>
    LowConfidence = 2,
    /// <summary>正確 NG：人工與推理皆為 NG。</summary>
    CorrectNg = 3,
    /// <summary>正確 OK：人工與推理皆為 OK。</summary>
    CorrectOk = 4
}

/// <summary>P1-3：圖級（OK／NG）混淆矩陣與指標。</summary>
public sealed class SegmentationImageLevelMetrics
{
    public int TruePositive { get; set; }
    public int FalsePositive { get; set; }
    public int TrueNegative { get; set; }
    public int FalseNegative { get; set; }
    public int Total => TruePositive + FalsePositive + TrueNegative + FalseNegative;
    public double Precision { get; set; }
    public double Recall { get; set; }
    public double F1 { get; set; }
    /// <summary>漏檢率＝FN／(TP＋FN)。</summary>
    public double MissRate { get; set; }
    /// <summary>過殺率＝FP／(TN＋FP)。</summary>
    public double OverkillRate { get; set; }
    public bool PrecisionAvailable { get; set; } = true;
    public bool RecallAvailable { get; set; } = true;
    public string PrecisionUnavailableReason { get; set; } = "";
    public string RecallUnavailableReason { get; set; } = "";
}

/// <summary>P1-3：像素級指標（忽略 ignore 區域像素）。</summary>
public sealed class SegmentationPixelLevelMetrics
{
    public long TruePositive { get; set; }
    public long FalsePositive { get; set; }
    public long FalseNegative { get; set; }
    public long TrueNegative { get; set; }
    public long IgnoredPixels { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public double IoU { get; set; }
    public double Dice { get; set; }
    public bool PrecisionAvailable { get; set; } = true;
    public bool RecallAvailable { get; set; } = true;
    public bool DiceAvailable { get; set; } = true;
    public bool IoUAvailable { get; set; } = true;
    public string PrecisionUnavailableReason { get; set; } = "";
    public string RecallUnavailableReason { get; set; } = "";
    public string DiceUnavailableReason { get; set; } = "";
    public string IoUUnavailableReason { get; set; } = "";
}

/// <summary>P1-3：目標級（連通域）指標。</summary>
public sealed class SegmentationObjectLevelMetrics
{
    /// <summary>真實目標總數。</summary>
    public int GroundTruthObjects { get; set; }
    /// <summary>預測目標總數。</summary>
    public int PredictedObjects { get; set; }
    /// <summary>檢出目標數（成功配對的真實目標數）。</summary>
    public int DetectedObjects { get; set; }
    /// <summary>漏檢目標數。</summary>
    public int MissedObjects { get; set; }
    /// <summary>誤報目標數（未配對到任何真實目標的預測目標）。</summary>
    public int FalseAlarmObjects { get; set; }
    public double Recall { get; set; }
    public double Precision { get; set; }
    public bool RecallAvailable { get; set; } = true;
    public bool PrecisionAvailable { get; set; } = true;
    public string RecallUnavailableReason { get; set; } = "";
    public string PrecisionUnavailableReason { get; set; } = "";
    /// <summary>配對使用的 IoU 門檻。</summary>
    public double MatchIou { get; set; } = 0.1;
}

/// <summary>P1-3：閾值掃描的一個點（由真實機率圖重新套用閾值與後處理計算）。</summary>
public sealed class SegmentationThresholdScanPoint
{
    public double Threshold { get; set; }
    public int TruePositive { get; set; }
    public int FalsePositive { get; set; }
    public int TrueNegative { get; set; }
    public int FalseNegative { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public double F1 { get; set; }
    public double MissRate { get; set; }
    public double OverkillRate { get; set; }
}

/// <summary>P1-3：PR 曲線與閾值掃描結果。</summary>
public sealed class SegmentationPrCurveResult
{
    /// <summary>是否有可用的真實機率圖；false 時 UI 顯示「尚無評估資料」，不畫曲線。</summary>
    public bool HasData { get; set; }
    public string Message { get; set; } = "尚無評估資料";
    public List<SegmentationThresholdScanPoint> Points { get; set; } = new();
    /// <summary>PR 曲線下面積（梯形積分）。</summary>
    public double AveragePrecision { get; set; }
    public double? BestF1Threshold { get; set; }
    public double BestF1 { get; set; }
    /// <summary>零漏檢（漏檢率＝0）下過殺率最低的閾值；沒有任何閾值可零漏檢時為 null。</summary>
    public double? ZeroMissThreshold { get; set; }
    public double? ZeroMissOverkillRate { get; set; }
    /// <summary>參與掃描的影像數（有真實機率圖者）。</summary>
    public int ScannedImages { get; set; }
    /// <summary>沒有推理快取而未參與掃描的影像數。</summary>
    public int SkippedImages { get; set; }
}

/// <summary>P1-3：誤判與低信心樣本清單的一列。</summary>
public sealed class SegmentationEvalCaseRow
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public SegmentationEvalCaseKind Kind { get; set; }
    public string KindName { get; set; } = "";
    public bool GroundTruthNg { get; set; }
    public bool PredictedNg { get; set; }
    public string GroundTruthState => GroundTruthNg ? "NG" : "OK";
    public string PredictedState => PredictedNg ? "NG" : "OK";
    /// <summary>最高前景機率；沒有機率圖時為 -1。</summary>
    public double MaxForegroundScore { get; set; } = -1;
    public double PixelIoU { get; set; }
    /// <summary>真實目標數。</summary>
    public int GroundTruthObjects { get; set; }
    /// <summary>目標檢出數（配對成功的真實目標數）。</summary>
    public int DetectedObjects { get; set; }
    public int PredictedObjects { get; set; }
    /// <summary>最高前景機率是否落在閾值 ±0.12 邊界帶（誤判樣本也可能同時為低信心）。</summary>
    public bool NearThreshold { get; set; }
    public bool InTrainSet { get; set; }
    public bool HasProbability { get; set; }
}

/// <summary>P1-3：監督分割升級評估報告（三層級指標＋PR 曲線＋誤判清單）。</summary>
public sealed class SegmentationDetailedEvaluation
{
    public bool HasData { get; set; }
    public string Message { get; set; } = "尚無評估資料";
    public double PixelThreshold { get; set; }
    public int EvaluatedImages { get; set; }
    public int ImagesWithoutPrediction { get; set; }
    public SegmentationImageLevelMetrics ImageLevel { get; set; } = new();
    public SegmentationPixelLevelMetrics PixelLevel { get; set; } = new();
    public SegmentationObjectLevelMetrics ObjectLevel { get; set; } = new();
    public SegmentationPrCurveResult PrCurve { get; set; } = new();
    public List<SegmentationEvalCaseRow> Cases { get; set; } = new();
}

/// <summary>
/// P1-3 監督分割評估升級：圖級＋像素級＋目標級真實指標、PR 曲線與閾值掃描、誤判／低信心清單與加入訓練集。
/// 所有數值都由真實標注與真實推理結果（機率圖快取）計算，沒有資料時回傳「尚無評估資料」。
/// </summary>
public static partial class SegmentationEvaluationEngine
{
    /// <summary>低信心邊界帶寬度（目前像素閾值 ±0.12）。</summary>
    public const double LowConfidenceBand = 0.12;

    /// <summary>目標級配對預設 IoU 門檻。</summary>
    public const double DefaultObjectMatchIou = 0.1;

    /// <summary>閾值掃描起點。</summary>
    public const double ScanStart = 0.05;

    /// <summary>閾值掃描終點。</summary>
    public const double ScanEnd = 0.95;

    /// <summary>閾值掃描步進。</summary>
    public const double ScanStep = 0.05;

    public static string CaseKindName(SegmentationEvalCaseKind kind) => kind switch
    {
        SegmentationEvalCaseKind.Miss => "漏檢",
        SegmentationEvalCaseKind.FalseAlarm => "誤報",
        SegmentationEvalCaseKind.LowConfidence => "低信心",
        SegmentationEvalCaseKind.CorrectNg => "正確 NG",
        _ => "正確 OK"
    };

    /// <summary>掃描閾值清單：0.05、0.10、…、0.95（共 19 點）。</summary>
    public static List<double> ScanThresholds()
    {
        var list = new List<double>();
        int count = (int)Math.Round((ScanEnd - ScanStart) / ScanStep) + 1;
        for (int i = 0; i < count; i++)
            list.Add(Math.Round(ScanStart + i * ScanStep, 4));
        return list;
    }

    /// <summary>
    /// 計算三層級指標、PR 曲線與誤判清單。
    /// <paramref name="infer"/> 為目前推理／後處理參數（像素閾值以外的區域閾值、特徵閾值與後處理過濾皆沿用）。
    /// 只有帶有真實機率圖（<see cref="EvaluationImageSample.Probability"/>）的影像才參與評估；
    /// 沒有任何機率圖時回傳 HasData=false。
    /// </summary>
    public static SegmentationDetailedEvaluation EvaluateDetailed(
        IReadOnlyList<EvaluationImageSample> images,
        SegmentationInferConfig infer,
        double objectMatchIou = DefaultObjectMatchIou)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(infer);
        var result = new SegmentationDetailedEvaluation { PixelThreshold = Math.Clamp(infer.PixelThreshold, 0, 1) };

        var usable = new List<(EvaluationImageSample Sample, ProbabilityMap Map)>();
        int without = 0;
        foreach (var img in images)
        {
            if (img.Width <= 0 || img.Height <= 0)
                continue;
            if (img.Probability is { } map && map.Width == img.Width && map.Height == img.Height &&
                map.Scores.Length >= map.Width * map.Height * Math.Max(1, map.NumClasses))
                usable.Add((img, map));
            else
                without++;
        }

        result.ImagesWithoutPrediction = without;
        if (usable.Count == 0)
        {
            result.HasData = false;
            result.Message = "尚無評估資料（沒有推理快取，請先執行推理）。";
            result.PrCurve = new SegmentationPrCurveResult { HasData = false, Message = "尚無評估資料", SkippedImages = without };
            return result;
        }

        result.HasData = true;
        result.EvaluatedImages = usable.Count;
        result.Message = without == 0
            ? $"已評估 {usable.Count} 張（全部來自真實推理快取）。"
            : $"已評估 {usable.Count} 張；另有 {without} 張沒有推理快取，未列入評估。";

        // 目前閾值下的三層級指標與清單：由機率圖重新套用目前閾值與後處理，與閾值掃描同一套計算。
        var current = CloneInfer(infer);
        var perImage = new List<PerImageEval>();
        foreach (var (sample, map) in usable)
            perImage.Add(EvaluateOne(sample, map, current, objectMatchIou));

        result.ImageLevel = AggregateImage(perImage);
        result.PixelLevel = AggregatePixel(perImage);
        result.ObjectLevel = AggregateObject(perImage, objectMatchIou);

        double threshold = result.PixelThreshold;
        foreach (var p in perImage)
        {
            var kind = Classify(p, threshold);
            result.Cases.Add(new SegmentationEvalCaseRow
            {
                ImageId = p.Sample.ImageId,
                FileName = p.Sample.FileName,
                Kind = kind,
                KindName = CaseKindName(kind),
                GroundTruthNg = p.GtNg,
                PredictedNg = p.PredNg,
                MaxForegroundScore = p.MaxForeground,
                PixelIoU = p.PixelIoU,
                GroundTruthObjects = p.GtObjects,
                DetectedObjects = p.DetectedObjects,
                PredictedObjects = p.PredObjects,
                NearThreshold = IsNearThreshold(p.MaxForeground, threshold),
                InTrainSet = p.Sample.InTrainSet,
                HasProbability = true
            });
        }

        result.PrCurve = ScanThresholds(usable, infer, without);
        return result;
    }

    /// <summary>在 [0.05, 0.95] 以 0.05 步進掃描像素閾值，每點都由真實機率圖重算圖級指標。</summary>
    public static SegmentationPrCurveResult ScanThresholds(
        IReadOnlyList<EvaluationImageSample> images,
        SegmentationInferConfig infer)
    {
        var usable = new List<(EvaluationImageSample Sample, ProbabilityMap Map)>();
        int without = 0;
        foreach (var img in images)
        {
            if (img.Width <= 0 || img.Height <= 0)
                continue;
            if (img.Probability is { } map && map.Width == img.Width && map.Height == img.Height)
                usable.Add((img, map));
            else
                without++;
        }

        if (usable.Count == 0)
            return new SegmentationPrCurveResult { HasData = false, Message = "尚無評估資料", SkippedImages = without };
        return ScanThresholds(usable, infer, without);
    }

    private static SegmentationPrCurveResult ScanThresholds(
        List<(EvaluationImageSample Sample, ProbabilityMap Map)> usable,
        SegmentationInferConfig infer,
        int skipped)
    {
        var curve = new SegmentationPrCurveResult
        {
            HasData = true,
            ScannedImages = usable.Count,
            SkippedImages = skipped
        };

        int gtNgCount = usable.Count(u => HasDefect(u.Sample.GroundTruth, u.Sample.Ignore));
        foreach (double t in ScanThresholds())
        {
            var cfg = CloneInfer(infer);
            cfg.PixelThreshold = t;
            var list = new List<PerImageEval>(usable.Count);
            foreach (var (sample, map) in usable)
            {
                var applied = SegmentationThresholdEngine.Apply(map, cfg, sample.Gray);
                bool gtNg = HasDefect(sample.GroundTruth, sample.Ignore);
                bool predNg = HasDefect(applied.Mask, sample.Ignore);
                list.Add(new PerImageEval { Sample = sample, GtNg = gtNg, PredNg = predNg });
            }

            var m = AggregateImage(list);
            curve.Points.Add(new SegmentationThresholdScanPoint
            {
                Threshold = t,
                TruePositive = m.TruePositive,
                FalsePositive = m.FalsePositive,
                TrueNegative = m.TrueNegative,
                FalseNegative = m.FalseNegative,
                Precision = m.Precision,
                Recall = m.Recall,
                F1 = m.F1,
                MissRate = m.MissRate,
                OverkillRate = m.OverkillRate
            });
        }

        curve.AveragePrecision = TrapezoidAp(curve.Points);

        // 最佳 F1：F1 相同時取過殺率較低者，再相同取較高閾值。
        var best = curve.Points
            .OrderByDescending(p => p.F1)
            .ThenBy(p => p.OverkillRate)
            .ThenByDescending(p => p.Threshold)
            .FirstOrDefault();
        if (best is not null && gtNgCount > 0)
        {
            curve.BestF1Threshold = best.Threshold;
            curve.BestF1 = best.F1;
        }

        // 零漏檢下最低過殺：必須真的有 NG 樣本才有意義。
        if (gtNgCount > 0)
        {
            var zero = curve.Points
                .Where(p => p.FalseNegative == 0)
                .OrderBy(p => p.OverkillRate)
                .ThenByDescending(p => p.Threshold)
                .FirstOrDefault();
            if (zero is not null)
            {
                curve.ZeroMissThreshold = zero.Threshold;
                curve.ZeroMissOverkillRate = zero.OverkillRate;
            }
        }

        curve.Message = $"已掃描 {curve.Points.Count} 組閾值，共 {usable.Count} 張真實推理結果。";
        return curve;
    }

    /// <summary>PR 曲線下面積：依召回率排序後做梯形積分；點數不足或無變化時回傳 0，不會產生 NaN。</summary>
    public static double TrapezoidAp(IReadOnlyList<SegmentationThresholdScanPoint> points)
    {
        if (points is null || points.Count < 2)
            return 0;
        var ordered = points
            .Where(p => double.IsFinite(p.Recall) && double.IsFinite(p.Precision))
            .OrderBy(p => p.Recall)
            .ThenBy(p => p.Precision)
            .ToList();
        if (ordered.Count < 2)
            return 0;
        double area = 0;
        for (int i = 1; i < ordered.Count; i++)
        {
            double dx = ordered[i].Recall - ordered[i - 1].Recall;
            if (dx <= 0)
                continue;
            area += dx * (ordered[i].Precision + ordered[i - 1].Precision) / 2.0;
        }

        if (!double.IsFinite(area))
            return 0;
        return Math.Clamp(area, 0, 1);
    }

    /// <summary>
    /// 將勾選的誤判／低信心樣本加入該節點訓練集：已在訓練集者略過（避免重複），
    /// 原本在測試集者移到訓練集，並由呼叫端持久化。回傳實際新增筆數。
    /// </summary>
    public static int AddImagesToTrainSet(DatasetSplitDocument split, IEnumerable<string> imageIds)
    {
        ArgumentNullException.ThrowIfNull(split);
        if (imageIds is null)
            return 0;
        split.TrainImageIds ??= new List<string>();
        split.TestImageIds ??= new List<string>();
        var train = new HashSet<string>(split.TrainImageIds, StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var raw in imageIds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string id = raw.Trim();
            if (!train.Add(id))
                continue;
            split.TrainImageIds.Add(id);
            split.TestImageIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            added++;
        }

        return added;
    }

    /// <summary>計算機率圖每個像素的前景機率（類別 1 以上的最大值）。</summary>
    public static float[] ForegroundProbability(ProbabilityMap map)
    {
        int pixels = Math.Max(0, map.Width * map.Height);
        var fg = new float[pixels];
        int classes = map.NumClasses;
        if (classes <= 1 || map.Scores.Length < pixels * classes)
            return fg;
        for (int c = 1; c < classes; c++)
        {
            int offset = c * pixels;
            for (int i = 0; i < pixels; i++)
            {
                float v = map.Scores[offset + i];
                if (float.IsFinite(v) && v > fg[i])
                    fg[i] = v;
            }
        }

        return fg;
    }

    private sealed class PerImageEval
    {
        public EvaluationImageSample Sample { get; set; } = new();
        public bool GtNg { get; set; }
        public bool PredNg { get; set; }
        public double MaxForeground { get; set; }
        public long Tp { get; set; }
        public long Fp { get; set; }
        public long Fn { get; set; }
        public long Tn { get; set; }
        public long Ignored { get; set; }
        public double PixelIoU { get; set; }
        public int GtObjects { get; set; }
        public int PredObjects { get; set; }
        public int DetectedObjects { get; set; }
    }

    private static PerImageEval EvaluateOne(
        EvaluationImageSample sample,
        ProbabilityMap map,
        SegmentationInferConfig infer,
        double matchIou)
    {
        var applied = SegmentationThresholdEngine.Apply(map, infer, sample.Gray);
        var pred = applied.Mask;
        var gt = sample.GroundTruth;
        var ignore = sample.Ignore;
        int n = Math.Min(gt.Length, pred.Length);
        n = Math.Min(n, sample.Width * sample.Height);

        var fg = ForegroundProbability(map);
        double maxFg = 0;
        long tp = 0, fp = 0, fn = 0, tn = 0, ignored = 0;
        bool gtNg = false, predNg = false;
        for (int i = 0; i < n; i++)
        {
            if (ignore is not null && i < ignore.Length && ignore[i] != 0)
            {
                ignored++;
                continue;
            }

            if (i < fg.Length && fg[i] > maxFg)
                maxFg = fg[i];
            bool g = gt[i] != 0;
            bool p = pred[i] != 0;
            gtNg |= g;
            predNg |= p;
            if (g && p) tp++;
            else if (!g && p) fp++;
            else if (g) fn++;
            else tn++;
        }

        var gtRegions = RegionsOf(gt, sample.Width, sample.Height, ignore);
        var predRegions = applied.Regions.Count > 0 || pred.Any(v => v != 0)
            ? ClearIgnored(applied.Regions, ignore)
            : new List<PredictedRegion>();
        int detected = MatchObjects(gtRegions, predRegions, matchIou);

        long union = tp + fp + fn;
        return new PerImageEval
        {
            Sample = sample,
            GtNg = gtNg,
            PredNg = predNg,
            MaxForeground = maxFg,
            Tp = tp,
            Fp = fp,
            Fn = fn,
            Tn = tn,
            Ignored = ignored,
            PixelIoU = union == 0 ? (gtNg || predNg ? 0 : 1) : tp / (double)union,
            GtObjects = gtRegions.Count,
            PredObjects = predRegions.Count,
            DetectedObjects = detected
        };
    }

    /// <summary>移除落在 ignore 區域內的預測像素後重新取連通域，確保目標級統計同樣忽略 ignore。</summary>
    private static List<PredictedRegion> ClearIgnored(List<PredictedRegion> regions, byte[]? ignore)
    {
        if (ignore is null)
            return regions.ToList();
        var result = new List<PredictedRegion>();
        // 預測區域本身已是連通域；若部分像素被 ignore 蓋住，僅剔除這些像素，不重新分割（保守且不改變類別）。
        foreach (var r in regions)
        {
            var kept = r.PixelIndices.Where(i => i >= ignore.Length || ignore[i] == 0).ToList();
            if (kept.Count == 0)
                continue;
            if (kept.Count == r.PixelIndices.Count)
            {
                result.Add(r);
                continue;
            }

            result.Add(new PredictedRegion
            {
                ClassId = r.ClassId,
                Area = kept.Count,
                Score = r.Score,
                PixelIndices = kept
            });
        }

        return result;
    }

    /// <summary>
    /// 目標級一對一貪婪配對：同類別且（IoU ≥ 門檻，或交集佔較小目標面積 ≥ 門檻的實質重疊）視為命中。
    /// </summary>
    private static int MatchObjects(List<PredictedRegion> gt, List<PredictedRegion> pred, double matchIou)
    {
        var used = new bool[pred.Count];
        int matched = 0;
        foreach (var g in gt)
        {
            int best = -1;
            double bestScore = -1;
            var set = g.PixelIndices.ToHashSet();
            for (int i = 0; i < pred.Count; i++)
            {
                if (used[i] || pred[i].ClassId != g.ClassId)
                    continue;
                int inter = 0;
                foreach (var idx in pred[i].PixelIndices)
                    if (set.Contains(idx)) inter++;
                if (inter == 0)
                    continue;
                int union = g.PixelIndices.Count + pred[i].PixelIndices.Count - inter;
                double iou = union <= 0 ? 0 : inter / (double)union;
                int smaller = Math.Min(g.PixelIndices.Count, pred[i].PixelIndices.Count);
                double cover = smaller <= 0 ? 0 : inter / (double)smaller;
                if (iou < matchIou && cover < matchIou)
                    continue;
                double score = Math.Max(iou, cover * 0.5);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }

            if (best >= 0)
            {
                used[best] = true;
                matched++;
            }
        }

        return matched;
    }

    private static SegmentationImageLevelMetrics AggregateImage(List<PerImageEval> list)
    {
        var m = new SegmentationImageLevelMetrics();
        foreach (var p in list)
        {
            if (p.GtNg && p.PredNg) m.TruePositive++;
            else if (!p.GtNg && p.PredNg) m.FalsePositive++;
            else if (p.GtNg) m.FalseNegative++;
            else m.TrueNegative++;
        }

        m.PrecisionAvailable = m.TruePositive + m.FalsePositive > 0;
        m.RecallAvailable = m.TruePositive + m.FalseNegative > 0;
        m.PrecisionUnavailableReason = m.PrecisionAvailable ? "" : "沒有預測為 NG 的影像，圖級精確率無法計算";
        m.RecallUnavailableReason = m.RecallAvailable ? "" : "標註中沒有 NG 影像，圖級召回率無法計算";
        m.Precision = SafeDiv(m.TruePositive, m.TruePositive + m.FalsePositive);
        m.Recall = SafeDiv(m.TruePositive, m.TruePositive + m.FalseNegative);
        m.F1 = SafeDiv(2 * m.Precision * m.Recall, m.Precision + m.Recall);
        m.MissRate = SafeDiv(m.FalseNegative, m.TruePositive + m.FalseNegative);
        m.OverkillRate = SafeDiv(m.FalsePositive, m.TrueNegative + m.FalsePositive);
        return m;
    }

    private static SegmentationPixelLevelMetrics AggregatePixel(List<PerImageEval> list)
    {
        var m = new SegmentationPixelLevelMetrics();
        foreach (var p in list)
        {
            m.TruePositive += p.Tp;
            m.FalsePositive += p.Fp;
            m.FalseNegative += p.Fn;
            m.TrueNegative += p.Tn;
            m.IgnoredPixels += p.Ignored;
        }

        m.PrecisionAvailable = m.TruePositive + m.FalsePositive > 0;
        m.RecallAvailable = m.TruePositive + m.FalseNegative > 0;
        m.IoUAvailable = m.TruePositive + m.FalsePositive + m.FalseNegative > 0;
        m.DiceAvailable = 2 * m.TruePositive + m.FalsePositive + m.FalseNegative > 0;
        m.PrecisionUnavailableReason = m.PrecisionAvailable ? "" : PixelMetricCalculator.NoPredictedForegroundReason;
        m.RecallUnavailableReason = m.RecallAvailable ? "" : PixelMetricCalculator.NoGroundTruthForegroundReason;
        m.IoUUnavailableReason = m.IoUAvailable ? "" : "沒有前景像素可計算 IoU";
        m.DiceUnavailableReason = m.DiceAvailable ? "" : "Dice 分母為 0，無法計算";
        m.Precision = SafeDiv(m.TruePositive, m.TruePositive + m.FalsePositive);
        m.Recall = SafeDiv(m.TruePositive, m.TruePositive + m.FalseNegative);
        m.IoU = SafeDiv(m.TruePositive, m.TruePositive + m.FalsePositive + m.FalseNegative);
        m.Dice = SafeDiv(2 * m.TruePositive, 2 * m.TruePositive + m.FalsePositive + m.FalseNegative);
        return m;
    }

    private static SegmentationObjectLevelMetrics AggregateObject(List<PerImageEval> list, double matchIou)
    {
        var m = new SegmentationObjectLevelMetrics { MatchIou = matchIou };
        foreach (var p in list)
        {
            m.GroundTruthObjects += p.GtObjects;
            m.PredictedObjects += p.PredObjects;
            m.DetectedObjects += p.DetectedObjects;
        }

        m.MissedObjects = m.GroundTruthObjects - m.DetectedObjects;
        m.FalseAlarmObjects = m.PredictedObjects - m.DetectedObjects;
        m.RecallAvailable = m.GroundTruthObjects > 0;
        m.PrecisionAvailable = m.PredictedObjects > 0;
        m.RecallUnavailableReason = m.RecallAvailable ? "" : "沒有真實目標，目標級召回率無法計算";
        m.PrecisionUnavailableReason = m.PrecisionAvailable ? "" : "沒有預測目標，目標級精確率無法計算";
        m.Recall = SafeDiv(m.DetectedObjects, m.GroundTruthObjects);
        m.Precision = SafeDiv(m.DetectedObjects, m.PredictedObjects);
        return m;
    }

    private static SegmentationEvalCaseKind Classify(PerImageEval p, double threshold)
    {
        if (p.GtNg && !p.PredNg)
            return SegmentationEvalCaseKind.Miss;
        if (!p.GtNg && p.PredNg)
            return SegmentationEvalCaseKind.FalseAlarm;
        if (IsNearThreshold(p.MaxForeground, threshold))
            return SegmentationEvalCaseKind.LowConfidence;
        return p.GtNg ? SegmentationEvalCaseKind.CorrectNg : SegmentationEvalCaseKind.CorrectOk;
    }

    private static bool IsNearThreshold(double maxForeground, double threshold) =>
        Math.Abs(maxForeground - threshold) <= LowConfidenceBand + 1e-9;

    private static double SafeDiv(double a, double b)
    {
        if (b <= 0)
            return 0;
        double v = a / b;
        return double.IsFinite(v) ? v : 0;
    }

    private static SegmentationInferConfig CloneInfer(SegmentationInferConfig src)
    {
        // 以 JSON 深拷貝，避免掃描時的 Clamp 或欄位修改影響呼叫端目前的參數。
        var json = JsonSerializer.Serialize(src);
        var copy = JsonSerializer.Deserialize<SegmentationInferConfig>(json) ?? new SegmentationInferConfig();
        return copy;
    }
}
