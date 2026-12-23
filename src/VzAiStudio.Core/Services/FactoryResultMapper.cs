using System.Text.Json;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 把各模組真實推理快取轉成工廠模式結果。沒有快取時誠實記錄失敗或空白，不產生假框。
/// </summary>
public static class FactoryResultMapper
{
    public static FactoryImageResult FromInference(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        string imageId,
        NativeCallResult inferResult)
    {
        return FromInference(session, project, node, imageId, inferResult, inferResult.Json);
    }

    public static FactoryImageResult FromInference(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        string imageId,
        NativeCallResult inferResult,
        string json)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(inferResult);

        var result = new FactoryImageResult
        {
            ImageId = imageId,
            NodeId = node.Id,
            TypeId = node.TypeId,
            Success = inferResult.Success,
            Message = inferResult.Message
        };

        if (!inferResult.Success)
            return result;

        try
        {
            FillFromCache(session, project, node, imageId, result, json);
        }
        catch (Exception ex)
        {
            result.Message = string.IsNullOrWhiteSpace(result.Message)
                ? "推理完成，但讀取結果快取失敗：" + ex.Message
                : result.Message + "；讀取結果快取失敗：" + ex.Message;
        }

        if (string.IsNullOrWhiteSpace(result.PredictedClass))
            result.PredictedClass = result.Items.Count > 0 ? result.Items[0].ClassName : (result.PredictedOk ? "OK" : "NG");
        return result;
    }

    private static void FillFromCache(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        string imageId,
        FactoryImageResult result,
        string json)
    {
        switch (node.TypeId)
        {
            case "segment":
                FillSegmentation(session, project, node.Id, imageId, result);
                break;
            case "detection":
                FillDetection(session, project, node.Id, imageId, result);
                break;
            case "vlm-detection":
                FillVlm(session, project, node.Id, imageId, result);
                break;
            case "classify":
                FillClassification(session, project, node.Id, imageId, result);
                break;
            case "unsuper-classify":
            case "el-unsuper-classify":
            case "el-anomaly-classify":
                FillUnsuperCls(session, project, node.Id, imageId, result);
                break;
            case "unsuper-segment":
            case "el-unsuper-segment":
                FillUnsuperSeg(session, project, node.Id, imageId, result);
                break;
            case "location":
            case "assembly-check":
            case "el-assembly-check":
                FillLocation(session, project, node, imageId, result, json);
                break;
            case "ocr":
            case "el-ocr":
                FillOcr(session, project, node, imageId, result, json);
                break;
            default:
                result.PredictedOk = true;
                result.PredictedClass = "OK";
                break;
        }
    }

    private static void FillSegmentation(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var map = session.Training.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (map is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到分割機率圖快取。";
            return;
        }

        result.ElapsedMs = map.ElapsedMs;
        var applied = SegmentationThresholdEngine.Apply(map, new SegmentationInferConfig());
        var palette = session.Segmentations.LoadOrCreate(project, nodeId).Palette;
        foreach (var region in applied.Regions)
        {
            var name = palette.Classes.FirstOrDefault(c => c.Id == region.ClassId)?.Name ?? $"類別{region.ClassId}";
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = nodeId,
                TypeId = "segment",
                ClassName = name,
                X = region.MinX,
                Y = region.MinY,
                Width = Math.Max(1, region.MaxX - region.MinX + 1),
                Height = Math.Max(1, region.MaxY - region.MinY + 1),
                Area = region.Area,
                LongSide = region.LongSide,
                ShortSide = region.ShortSide,
                Score = region.Score
            });
        }

        result.PredictedOk = result.Items.Count == 0;
        result.PredictedClass = result.PredictedOk ? "OK" : result.Items[0].ClassName;
    }

    private static void FillDetection(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var cache = session.DetectionTraining.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到檢測快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        var palette = session.Detections.LoadOrCreate(project, nodeId).Palette;
        foreach (var box in cache.RawBoxes)
        {
            var name = palette.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
            result.Items.Add(BoxItem(imageId, nodeId, "detection", name, box.X, box.Y, box.Width, box.Height, 0, box.Score));
        }

        result.PredictedOk = result.Items.Count == 0;
        result.PredictedClass = result.PredictedOk ? "OK" : result.Items.OrderByDescending(i => i.Score).First().ClassName;
    }

    private static void FillVlm(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var cache = session.VlmTraining.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到 VLM 檢測快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        foreach (var box in cache.RawBoxes)
        {
            var name = string.IsNullOrWhiteSpace(box.ClassName) ? $"類別{box.ClassId}" : box.ClassName;
            result.Items.Add(BoxItem(imageId, nodeId, "vlm-detection", name, box.X, box.Y, box.Width, box.Height, 0, box.Score));
        }

        result.PredictedOk = result.Items.Count == 0;
        result.PredictedClass = result.PredictedOk ? "OK" : result.Items.OrderByDescending(i => i.Score).First().ClassName;
    }

    private static void FillClassification(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var cache = session.ClassificationTraining.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到分類快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        var palette = session.Classifications.LoadOrCreate(project, nodeId).Palette;
        var name = palette.Classes.FirstOrDefault(c => c.Id == cache.PredictedClassId)?.Name ?? $"類別{cache.PredictedClassId}";
        result.Items.Add(new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = nodeId,
            TypeId = "classify",
            ClassName = name,
            Score = cache.Confidence
        });
        result.PredictedClass = name;
        result.PredictedOk = string.Equals(name, "OK", StringComparison.OrdinalIgnoreCase) || cache.PredictedClassId == 0;
    }

    private static void FillUnsuperCls(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var cache = session.UnsuperClsTraining.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到非監督分類快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        result.PredictedClass = string.IsNullOrWhiteSpace(cache.Judgment) ? "NG" : cache.Judgment;
        result.PredictedOk = string.Equals(result.PredictedClass, "OK", StringComparison.OrdinalIgnoreCase);
        result.Items.Add(new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = nodeId,
            TypeId = "unsuper-classify",
            ClassName = result.PredictedClass,
            Score = cache.Score
        });
    }

    private static void FillUnsuperSeg(StudioSession session, OpenProjectState project, string nodeId, string imageId, FactoryImageResult result)
    {
        var cache = session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, nodeId, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.Message = "推理回報成功，但找不到非監督分割快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        result.PredictedOk = cache.ImageScore < 0.5;
        result.PredictedClass = result.PredictedOk ? "OK" : "NG";
        if (!result.PredictedOk)
        {
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = nodeId,
                TypeId = "unsuper-segment",
                ClassName = "異常",
                Score = cache.ImageScore,
                Area = cache.Width * cache.Height,
                Width = cache.Width,
                Height = cache.Height,
                LongSide = Math.Max(cache.Width, cache.Height),
                ShortSide = Math.Min(cache.Width, cache.Height)
            });
        }
    }

    private static void FillLocation(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        string nodeId = node.Id;
        List<VzAiStudio.Core.Location.LocationPoint> points;
        VzAiStudio.Core.Location.LocationPalette palette;
        if (string.Equals(result.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            var asm = session.Assemblies.LoadOrCreate(project, nodeId);
            palette = asm.Palette;
            points = asm.Images.TryGetValue(imageId, out var rec) && rec.Views.TryGetValue("full", out var view)
                ? view.Points
                : [];
        }
        else
        {
            points = session.Locations.LoadPoints(project.RootPath, nodeId, imageId, "full");
            palette = session.Locations.LoadOrCreate(project, nodeId).Palette;
        }
        foreach (var p in points)
        {
            var name = palette.Classes.FirstOrDefault(c => c.Id == p.ClassId)?.Name ?? $"類別{p.ClassId}";
            result.Items.Add(BoxItem(imageId, nodeId, "location", name, p.X, p.Y, p.Width, p.Height, p.AngleDeg, p.Score));
        }

        if (result.Items.Count == 0)
            ParseJsonItems(json, imageId, nodeId, "location", result, "points", "keypoints");

        result.PredictedOk = result.Items.Count > 0;
        result.PredictedClass = result.Items.Count == 0 ? "NG" : result.Items[0].ClassName;
    }

    private static void FillOcr(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        string nodeId = node.Id;
        var boxes = session.Ocrs.LoadBoxes(project.RootPath, nodeId, imageId, "full");
        var palette = session.Ocrs.LoadOrCreate(project, nodeId).Palette;
        foreach (var box in boxes)
        {
            var name = !string.IsNullOrWhiteSpace(box.Text)
                ? box.Text
                : palette.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
            result.Items.Add(BoxItem(imageId, nodeId, "ocr", name, box.X, box.Y, box.Width, box.Height, box.AngleDeg, box.Score));
        }

        if (result.Items.Count == 0)
            ParseJsonItems(json, imageId, nodeId, "ocr", result, "chars", "boxes");

        result.PredictedOk = result.Items.Count > 0;
        result.PredictedClass = result.Items.Count == 0 ? "" : string.Concat(result.Items.Select(i => i.ClassName));
    }

    private static void ParseJsonItems(string json, string imageId, string nodeId, string typeId, FactoryImageResult result, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement arr = default;
            bool found = false;
            foreach (var key in keys)
            {
                if (doc.RootElement.TryGetProperty(key, out arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
                return;
            foreach (var item in arr.EnumerateArray())
            {
                double x = Num(item, "x");
                double y = Num(item, "y");
                double w = Num(item, "w", "width");
                double h = Num(item, "h", "height");
                double angle = Num(item, "angle", "angleDeg");
                double score = Num(item, "score");
                string name = item.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name) && item.TryGetProperty("classId", out var cid))
                    name = "類別" + cid.GetInt32();
                result.Items.Add(BoxItem(imageId, nodeId, typeId, string.IsNullOrWhiteSpace(name) ? "檢出" : name, x, y, Math.Max(1, w), Math.Max(1, h), angle, score));
            }
        }
        catch
        {
            // JSON 無法解析時維持空白，不產生假框。
        }
    }

    private static double Num(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        }

        return 0;
    }

    private static FactoryDetectionItem BoxItem(
        string imageId, string nodeId, string typeId, string className,
        double x, double y, double w, double h, double angle, double score)
    {
        double width = Math.Max(0, w);
        double height = Math.Max(0, h);
        return new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = nodeId,
            TypeId = typeId,
            ClassName = className,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            AngleDeg = angle,
            Area = width * height,
            LongSide = Math.Max(width, height),
            ShortSide = Math.Min(width, height),
            Score = score
        };
    }
}
