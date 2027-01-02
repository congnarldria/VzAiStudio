
using System.Text.Json;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Inference;

/// <summary>
/// 工廠模式（分支推理／全域推理）單張影像推理入口，與主畫面一鍵推理共用 <see cref="OneClickInferenceService"/>：
/// 1. 先把工廠影像檔（PNG／BMP／JPEG）解碼成 RGB 並使用真實寬高，不再把壓縮檔位元組直接交給原生引擎。
/// 2. 工廠影像若由常規 Input 匯入，以其來源專案影像識別碼查詢上游已套用「視圖轉換」；否則或未套用時回退整張原圖。
/// 3. 定位使用會寫入推理快取的路徑；VLM 檢測、分類不學習區等行為與主畫面一鍵推理一致。
/// 4. 套用視圖時，把各視圖的檢測框／定位點／VLM 框映回原圖座標並合併寫入工廠影像識別碼的快取，
///    讓工廠結果對應（FactoryResultMapper）能以工廠影像識別碼讀到原圖座標的結果。
/// 解碼失敗、缺檔、無模型或推理失敗時誠實回報失敗，不寫入假結果。
/// </summary>
public sealed class FactoryInferenceService
{
    private readonly StudioSession _session;
    private readonly OneClickInferenceService _core;

    public FactoryInferenceService(StudioSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _core = new OneClickInferenceService(session);
    }

    /// <summary>對工廠模式單張影像、單一已訓練模組執行推理，並轉成工廠模式結果。</summary>
    /// <param name="writeProbCache">分割機率圖是否寫入 predictions 磁碟快取。工廠／產線預設 false（免寫磁碟，結果保留在記憶體供結果對應讀回）；傳 true 可維持舊行為。</param>
    public FactoryImageResult InferOne(OpenProjectState project, FactoryImageRecord image, FlowNodeRecord node, bool writeProbCache = false)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(node);

        var path = Path.Combine(project.RootPath, image.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
            return Fail(image, node, "工廠影像缺檔。");

        RgbImageBuffer decoded;
        try
        {
            decoded = OneClickInferenceService.DecodeImageFile(path);
        }
        catch (Exception ex)
        {
            return Fail(image, node, "影像解碼失敗，未送入推理引擎：" + ex.Message);
        }

        // 工廠影像識別碼是匯入時新產生的，與常規 Input 影像識別碼不同；視圖與不學習區要以來源影像識別碼查詢。
        string viewLookupId = string.IsNullOrWhiteSpace(image.SourceProjectImageId) ? image.Id : image.SourceProjectImageId!;

        OneClickPreparedImage prepared;
        try
        {
            prepared = _core.Prepare(project, node.Id, image.Id, viewLookupId, decoded);
        }
        catch (Exception ex)
        {
            return Fail(image, node, "視圖裁切失敗，未送入推理引擎：" + ex.Message);
        }

        NativeCallResult infer;
        try
        {
            if (string.Equals(node.TypeId, SegmentationTrainingService.SegmentTypeId, StringComparison.OrdinalIgnoreCase))
                _session.Training.PreloadRfDetrSeg(project, node.Id, _session.Training.LoadThresholdsOrDefault(project.RootPath, node.Id));
            infer = _core.InferPrepared(project, node, image.Id, viewLookupId, prepared, writeProbCache);
        }
        catch (Exception ex)
        {
            infer = new NativeCallResult { Success = false, Message = "工廠推理失敗：" + ex.Message };
        }

        if (infer.Success && prepared.UsedUpstreamViews)
        {
            try
            {
                ConsolidateViewCaches(project, node, image.Id, prepared);
            }
            catch (Exception ex)
            {
                infer = new NativeCallResult { Success = false, Message = "推理完成，但合併視圖結果失敗：" + ex.Message };
            }
        }

        var mapped = FactoryResultMapper.FromInference(_session, project, node, image.Id, infer);
        RecordProductionDrift(project, image, node, mapped, path, decoded);
        return mapped;
    }

    /// <summary>
    /// P2-5ï¼šå·¥å» æ¨¡å¼æŽ¨è«–æˆåŠŸå¾Œï¼Œå°‡è©²æ¬¡çœŸå¯¦çµæžœå¯«å…¥ &lt;projectDir&gt;\monitoring\records.jsonlï¼Œä¾›ç”¢ç·šåˆ†æ•¸æ¼‚ç§»ç›£æŽ§ä½¿ç”¨ã€‚
    /// æŽ¨è«–å¤±æ•—ä¸è¨˜éŒ„ï¼ˆæ²’æœ‰çœŸå¯¦åˆ†æ•¸ï¼‰ï¼›ç›£æŽ§å¯«å…¥å¤±æ•—ä¹Ÿä¸å½±éŸ¿åŽŸæœ¬æŽ¨è«–å›žå‚³å€¼ã€‚
    /// </summary>
    private void RecordProductionDrift(OpenProjectState project, FactoryImageRecord image, FlowNodeRecord node, FactoryImageResult mapped, string sourcePath, RgbImageBuffer decoded)
    {
        if (!mapped.Success || string.IsNullOrWhiteSpace(project.RootPath))
            return;
        try
        {
            var scores = mapped.Items.Select(i => i.Score).Where(double.IsFinite).Select(s => Math.Clamp(s, 0, 1)).ToList();
            double maxScore = scores.Count > 0 ? scores.Max() : 0;
            double meanScore = scores.Count > 0 ? scores.Average() : 0;

            // åˆ†å‰²é¡žæ¨¡çµ„æ”¹ç”¨çœŸå¯¦æ©ŸçŽ‡åœ–çš„å‰æ™¯åˆ†æ•¸ï¼šæ²’æœ‰æª¢å‡ºå€åŸŸçš„ OK å½±åƒä¹Ÿèƒ½å–å¾—é€£çºŒåˆ†æ•¸ï¼Œæ¼‚ç§»åˆ¤æ–·æ‰æœ‰æ„ç¾©ã€‚
            if (node.TypeId == "segment")
            {
                var map = _session.Training.TryLoadPrediction(project.RootPath, node.Id, image.Id);
                if (map is not null)
                {
                    var fg = SegmentationEvaluationEngine.ForegroundProbability(map);
                    if (fg.Length > 0)
                    {
                        maxScore = fg.Max();
                        meanScore = fg.Average(v => (double)v);
                    }
                }
            }
            else if (node.TypeId is "unsuper-segment" or "el-unsuper-segment")
            {
                var cache = _session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, node.Id, image.Id);
                if (cache?.Scores is { Length: > 0 } s)
                {
                    var finite = s.Where(float.IsFinite).ToArray();
                    if (finite.Length > 0)
                    {
                        maxScore = finite.Max();
                        meanScore = finite.Average(v => (double)v);
                    }
                }
            }
            else if (node.TypeId == "classify" && !mapped.PredictedOk && scores.Count > 0)
            {
                // åˆ†é¡žçš„åˆ†æ•¸æ˜¯é æ¸¬é¡žåˆ¥ä¿¡å¿ƒï¼›åˆ¤ NG æ™‚ç›´æŽ¥æŽ¡ç”¨ã€‚
            }
            else if (node.TypeId == "classify" && mapped.PredictedOk && scores.Count > 0)
            {
                // åˆ¤ OK æ™‚ä»¥ã€Œéž OK çš„ç¨‹åº¦ã€ä½œç‚ºç¼ºé™·åˆ†æ•¸ï¼Œåˆ†æ•¸è¶Šé«˜è¶ŠæŽ¥è¿‘ NGã€‚
                maxScore = 1 - scores.Max();
                meanScore = 1 - scores.Average();
            }

            double area = mapped.Items.Sum(i => Math.Max(0, i.Area));
            double pixels = Math.Max(1, (double)decoded.Width * decoded.Height);
            var record = new ProductionInferenceRecord
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                NodeId = node.Id,
                ModuleType = node.TypeId,
                SourceImagePath = Path.GetFullPath(sourcePath),
                FactoryImageId = image.Id,
                PredictedNg = !mapped.PredictedOk,
                MaxDefectScore = Math.Clamp(maxScore, 0, 1),
                MeanDefectScore = Math.Clamp(meanScore, 0, 1),
                DefectCount = mapped.Items.Count,
                DefectAreaRatio = Math.Clamp(area / pixels, 0, 1)
            };
            new ProductionDriftMonitorService(project.RootPath).RecordInference(record);
        }
        catch
        {
            // ç›£æŽ§ç´€éŒ„å¤±æ•—ä¸å½±éŸ¿å·¥å» æŽ¨è«–çµæžœã€‚
        }
    }
    private static FactoryImageResult Fail(FactoryImageRecord image, FlowNodeRecord node, string message) => new()
    {
        ImageId = image.Id,
        NodeId = node.Id,
        TypeId = node.TypeId,
        Success = false,
        Message = message
    };

    /// <summary>把套用視圖後各視圖的推理快取映回原圖座標，合併寫入工廠影像識別碼的快取。</summary>
    private void ConsolidateViewCaches(OpenProjectState project, FlowNodeRecord node, string factoryImageId, OneClickPreparedImage prepared)
    {
        string root = project.RootPath;
        int ow = prepared.Original.Width, oh = prepared.Original.Height;
        switch (node.TypeId)
        {
            case "detection":
            {
                var merged = new Detection.DetectionPredictionCache { ImageId = factoryImageId, Width = ow, Height = oh };
                foreach (var view in prepared.Views)
                {
                    var cache = _session.DetectionTraining.TryLoadPrediction(root, node.Id, view.CacheId)
                        ?? throw new InvalidOperationException("找不到檢測視圖快取 " + view.CacheId);
                    merged.ElapsedMs += cache.ElapsedMs;
                    foreach (var box in cache.RawBoxes)
                    {
                        var m = ViewImageCropper.MapBoxToOriginal(view.View, box.X, box.Y, box.Width, box.Height);
                        merged.RawBoxes.Add(new Detection.DetectionBox
                        {
                            Id = box.Id, ClassId = box.ClassId, Score = box.Score, Visible = box.Visible,
                            X = m.X, Y = m.Y, Width = m.Width, Height = m.Height
                        });
                    }
                }
                _session.DetectionTraining.SavePrediction(root, node.Id, merged);
                break;
            }
            case "vlm-detection":
            {
                var merged = new VlmPredictionCache { ImageId = factoryImageId, Width = ow, Height = oh };
                foreach (var view in prepared.Views)
                {
                    var cache = _session.VlmTraining.TryLoadPrediction(root, node.Id, view.CacheId)
                        ?? throw new InvalidOperationException("找不到 VLM 檢測視圖快取 " + view.CacheId);
                    merged.ElapsedMs += cache.ElapsedMs;
                    if (string.IsNullOrEmpty(merged.Backend)) merged.Backend = cache.Backend;
                    if (string.IsNullOrEmpty(merged.Honesty)) merged.Honesty = cache.Honesty;
                    foreach (var box in cache.RawBoxes)
                    {
                        var m = ViewImageCropper.MapBoxToOriginal(view.View, box.X, box.Y, box.Width, box.Height);
                        merged.RawBoxes.Add(new VlmBox
                        {
                            Id = box.Id, ClassId = box.ClassId, ClassName = box.ClassName, Score = box.Score,
                            Reason = box.Reason, Visible = box.Visible,
                            X = m.X, Y = m.Y, Width = m.Width, Height = m.Height
                        });
                    }
                }
                _session.VlmTraining.SavePrediction(root, node.Id, merged);
                break;
            }
            case "location":
            case "assembly-check":
            {
                var merged = new LocationPredictionCache { ImageId = factoryImageId };
                foreach (var view in prepared.Views)
                {
                    var cache = _session.LocationTraining.TryLoadPrediction(root, node.Id, view.CacheId)
                        ?? throw new InvalidOperationException("找不到定位視圖快取 " + view.CacheId);
                    merged.ElapsedMs += cache.ElapsedMs;
                    foreach (var p in cache.RawPoints)
                    {
                        // 定位點 x、y 為中心座標。
                        var c = p.Clone();
                        var mapped = ViewImageCropper.MapPointToOriginal(view.View, p.X, p.Y);
                        c.X = mapped.X;
                        c.Y = mapped.Y;
                        if (view.View is not null)
                            c.AngleDeg = ViewGeometry.NormalizeAngleDeg(p.AngleDeg + view.View.AngleDeg);
                        merged.RawPoints.Add(c);
                    }
                }
                _session.LocationTraining.SavePrediction(root, node.Id, merged);
                break;
            }
            case "classify":
            {
                if (prepared.Views.Count <= 1)
                    break; // 單視圖時快取識別碼即工廠影像識別碼。
                Classification.ClassificationPredictionCache? chosen = null;
                double elapsed = 0;
                foreach (var view in prepared.Views)
                {
                    var cache = _session.ClassificationTraining.TryLoadPrediction(root, node.Id, view.CacheId)
                        ?? throw new InvalidOperationException("找不到分類視圖快取 " + view.CacheId);
                    elapsed += cache.ElapsedMs;
                    // 任一視圖判為非 OK 類別時優先採用；同類別取信心較高者。
                    if (chosen is null ||
                        (chosen.PredictedClassId == 0 && cache.PredictedClassId != 0) ||
                        ((chosen.PredictedClassId == 0) == (cache.PredictedClassId == 0) && cache.Confidence > chosen.Confidence))
                        chosen = cache;
                }
                if (chosen is null)
                    break;
                _session.ClassificationTraining.SavePrediction(root, node.Id, new Classification.ClassificationPredictionCache
                {
                    ImageId = factoryImageId,
                    Width = ow,
                    Height = oh,
                    PredictedClassId = chosen.PredictedClassId,
                    Confidence = chosen.Confidence,
                    Scores = chosen.Scores.ToList(),
                    ElapsedMs = elapsed,
                    Heatmap = []
                });
                break;
            }
            case "unsuper-classify":
            {
                if (prepared.Views.Count <= 1)
                    break;
                Anomaly.UnsupervisedClsPrediction? chosen = null;
                double elapsed = 0;
                foreach (var view in prepared.Views)
                {
                    var cache = _session.UnsuperClsTraining.TryLoadPrediction(root, node.Id, view.CacheId)
                        ?? throw new InvalidOperationException("找不到非監督分類視圖快取 " + view.CacheId);
                    elapsed += cache.ElapsedMs;
                    if (chosen is null || cache.Score > chosen.Score)
                        chosen = cache;
                }
                if (chosen is null)
                    break;
                var dir = Path.Combine(UnsupervisedClsTrainingService.NodeDir(root, node.Id), StudioFormat.PredictionsFolderName);
                Directory.CreateDirectory(dir);
                JsonFileStore.Write(
                    Path.Combine(dir, SegmentationService.ValidateId(factoryImageId, "影像識別碼") + StudioFormat.UnsuperClsPredictionSuffix),
                    new Anomaly.UnsupervisedClsPrediction
                    {
                        ImageId = factoryImageId,
                        Score = chosen.Score,
                        Judgment = chosen.Judgment,
                        DefectRadius = chosen.DefectRadius,
                        ElapsedMs = elapsed
                    });
                break;
            }
            // 分割與非監督分割已由共用流程映回原圖並寫入工廠影像識別碼快取；OCR 已在共用流程合併為原圖座標 JSON。
        }
    }
}
