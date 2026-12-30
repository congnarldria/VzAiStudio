using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Tooling;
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
            result.Success = false;
            result.PredictedOk = false;
            result.Message = string.IsNullOrWhiteSpace(result.Message)
                ? "推理完成，但讀取結果快取失敗：" + ex.Message
                : result.Message + "；讀取結果快取失敗：" + ex.Message;
        }

        if (!result.Success)
        {
            result.PredictedOk = false;
            if (string.IsNullOrWhiteSpace(result.PredictedClass))
                result.PredictedClass = "失敗";
            return result;
        }

        if (node.TypeId != "segment" && FlowNodeRoles.IsLocateTarget(project, node.Id))
        {
            result.PredictedOk = FlowNodeRoles.IsPass(true, result.Items.Count);
            result.PredictedClass = FlowNodeRoles.DescribeTargets(result.Items.Count);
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
                FillUnsuperCls(session, project, node.Id, imageId, result);
                break;
            case "unsuper-segment":
                FillUnsuperSeg(session, project, node.Id, imageId, result);
                break;
            case "location":
            case "assembly-check":
                FillLocation(session, project, node, imageId, result, json);
                break;
            case "ocr":
                FillOcr(session, project, node, imageId, result, json);
                break;
            case "geometry-match":
                FillGeometricMatch(session, project, node, imageId, result, json);
                break;
            case "el-unsuper-segment":
                FillElUnsuperSeg(session, project, node, imageId, result, json);
                break;
            case "el-classify":
                FillElClassify(project, node, imageId, result, json);
                break;
            case "el-unsuper-classify":
                FillElUnsuperCls(project, node, imageId, result, json);
                break;
            case "el-anomaly-classify":
                FillElAnomalyCls(project, node, imageId, result, json);
                break;
            case "el-ocr":
                FillElOcr(project, node, imageId, result, json);
                break;
            case "el-assembly-check":
                FillElAssembly(project, node, imageId, result, json);
                break;
            case ToolRegistry.RegionCalcTypeId:
            case ToolRegistry.ImagePreprocessTypeId:
            case ToolRegistry.BlobAnalysisTypeId:
            case ToolRegistry.MeasurementTypeId:
            case ToolRegistry.BarcodeTypeId:
            case ToolRegistry.CameraCalibrationTypeId:
            case ToolRegistry.CustomRegionTypeId:
                FillVisionTool(session, project, node, imageId, result);
                break;
            default:
                result.Success = false;
                result.PredictedOk = false;
                result.PredictedClass = "未支援";
                result.Message = $"尚未支援的模組類型「{node.TypeId}」，無法映射工廠模式結果（不會誤標為 OK）。";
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
        // 與主畫面、一鍵推理共用同一套已保存的閾值與 P0-1 後處理規則（先前固定用預設值，會忽略已保存參數）。
        var infer = session.Training.LoadThresholdsOrDefault(project.RootPath, nodeId);
        byte[]? gray = infer.MinBackgroundGrayDiff > 0
            ? SegmentationPostProcessor.TryLoadGray(project.RootPath, imageId, map.Width, map.Height)
            : null;
        var applied = VzAiStudio.Core.Viewing.InstancePredictionStore.TryApply(session.Training, project.RootPath, nodeId, imageId, infer, gray)
            ?? SegmentationThresholdEngine.Apply(map, infer, gray);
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

        if (FlowNodeRoles.IsLocateTarget(project, nodeId))
        {
            int found = FlowNodeRoles.CountTargets(project, nodeId, applied.Regions.Select(r => ((int)r.ClassId, (int)r.Area)));
            result.PredictedOk = FlowNodeRoles.IsPass(true, found);
            result.PredictedClass = FlowNodeRoles.DescribeTargets(found);
            return;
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
        var infer = session.DetectionTraining.LoadThresholdsOrDefault(project.RootPath, nodeId);
        var filtered = Detection.DetectionNmsEngine.Apply(cache.RawBoxes, infer);
        foreach (var box in filtered)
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
        var infer = session.VlmTraining.LoadThresholdsOrDefault(project.RootPath, nodeId);
        var filtered = VlmDetection.VlmFilterEngine.Apply(cache.RawBoxes, infer);
        foreach (var box in filtered)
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
        var infer = session.UnsuperSegTraining.LoadInferOrDefault(project.RootPath, nodeId);
        var post = session.UnsuperSegTraining.RecalcFromCache(project.RootPath, nodeId, imageId, infer);
        foreach (var region in post.Regions)
        {
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = nodeId,
                TypeId = "unsuper-segment",
                ClassName = "缺陷",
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

        result.PredictedOk = !post.IsNg;
        result.PredictedClass = result.PredictedOk ? "OK" : "NG";
    }

    private static void FillLocation(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        string nodeId = node.Id;
        List<VzAiStudio.Core.Location.LocationPoint> points;
        VzAiStudio.Core.Location.LocationPalette palette;
        // 優先讀取定位推理快取（真實推理結果）；沒有快取時才退回標注點或推理 JSON。
        var prediction = session.LocationTraining.TryLoadPrediction(project.RootPath, nodeId, imageId);
        if (prediction is not null)
        {
            palette = string.Equals(result.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(result.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase)
                ? session.Assemblies.LoadOrCreate(project, nodeId).Palette
                : session.Locations.LoadOrCreate(project, nodeId).Palette;
            result.ElapsedMs = prediction.ElapsedMs;
            foreach (var p in prediction.RawPoints)
            {
                var pname = palette.Classes.FirstOrDefault(c => c.Id == p.ClassId)?.Name ?? $"類別{p.ClassId}";
                result.Items.Add(BoxItem(imageId, nodeId, "location", pname, p.X, p.Y, p.Width, p.Height, p.AngleDeg, p.Score));
            }

            ApplyLocationOrAssemblyJudgment(session, project, node, result, prediction.RawPoints);
            return;
        }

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

        ApplyLocationOrAssemblyJudgment(session, project, node, result, points);
    }

    /// <summary>定位以是否偵測到點位判定；裝配檢查改以布局模板真實計數判定。</summary>
    private static void ApplyLocationOrAssemblyJudgment(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        FactoryImageResult result,
        IReadOnlyList<VzAiStudio.Core.Location.LocationPoint> points)
    {
        if (string.Equals(result.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.TypeId, "el-assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            var judge = VzAiStudio.Core.AssemblyCheck.AssemblyInferenceJudge.Judge(session, project, node.Id, points);
            result.PredictedOk = judge.Ok;
            result.PredictedClass = judge.Ok ? "OK" : "NG";
            if (!string.IsNullOrWhiteSpace(judge.Summary))
                result.Message = judge.Summary;
            return;
        }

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
        {
            ParseJsonItems(json, imageId, nodeId, "ocr", result, cid =>
            {
                var cls = palette.Classes.FirstOrDefault(c => c.Id == cid);
                if (cls is null) return "類別" + cid;
                return !string.IsNullOrWhiteSpace(cls.Character) ? cls.Character : (!string.IsNullOrWhiteSpace(cls.Name) ? cls.Name : "類別" + cid);
            }, "chars", "boxes");
        }

        result.PredictedOk = result.Items.Count > 0;
        result.PredictedClass = result.Items.Count == 0 ? "" : string.Concat(result.Items.Select(i => i.ClassName));
    }

    private static void ParseJsonItems(string json, string imageId, string nodeId, string typeId, FactoryImageResult result, params string[] keys) =>
        ParseJsonItems(json, imageId, nodeId, typeId, result, null, keys);

    private static void ParseJsonItems(string json, string imageId, string nodeId, string typeId, FactoryImageResult result, Func<int, string>? resolveClassName, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (result.ElapsedMs <= 0 && doc.RootElement.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
                result.ElapsedMs = ems.GetDouble();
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
                if (string.IsNullOrWhiteSpace(name) && item.TryGetProperty("classId", out var cid) && cid.TryGetInt32(out var cidVal))
                    name = resolveClassName?.Invoke(cidVal) ?? ("類別" + cidVal);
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

    private static void FillGeometricMatch(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var doc = session.GeometricMatches.LoadOrCreate(project, node.Id);
        bool parsedFromJson = false;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var jdoc = JsonDocument.Parse(json);
                if (jdoc.RootElement.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
                    result.ElapsedMs = ems.GetDouble();
                if (jdoc.RootElement.TryGetProperty("matches", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    parsedFromJson = true;
                    foreach (var m in arr.EnumerateArray())
                    {
                        int cid = m.TryGetProperty("classId", out var c) && c.TryGetInt32(out var cv) ? cv : 1;
                        string name = m.TryGetProperty("className", out var cn) ? cn.GetString() ?? "" : "";
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            var tpl = doc.Templates.FirstOrDefault(t => t.ClassId == cid);
                            name = tpl is not null && !string.IsNullOrWhiteSpace(tpl.Name) ? tpl.Name : $"類別{cid}";
                        }
                        double x = Num(m, "x");
                        double y = Num(m, "y");
                        double w = Num(m, "width", "w");
                        double h = Num(m, "height", "h");
                        double angle = Num(m, "angleDeg", "angle");
                        double score = Num(m, "score");
                        result.Items.Add(BoxItem(imageId, node.Id, "geometry-match", name, x, y, Math.Max(1, w), Math.Max(1, h), angle, score));
                    }
                }
            }
            catch
            {
                parsedFromJson = false;
            }
        }

        if (!parsedFromJson)
        {
            if (!doc.LastResults.TryGetValue(imageId, out var hits))
            {
                result.Success = false;
                result.PredictedOk = false;
                result.Message = "推理回報成功，但找不到幾何匹配結果快取。";
                return;
            }

            foreach (var hit in hits)
            {
                var tpl = doc.Templates.FirstOrDefault(t => t.ClassId == hit.ClassId);
                string name = tpl is not null && !string.IsNullOrWhiteSpace(tpl.Name) ? tpl.Name : $"類別{hit.ClassId}";
                double w = tpl is not null && tpl.Width > 0 ? tpl.Width * hit.Scale : 1;
                double h = tpl is not null && tpl.Height > 0 ? tpl.Height * hit.Scale : 1;
                result.Items.Add(BoxItem(imageId, node.Id, "geometry-match", name, hit.X, hit.Y, Math.Max(1, w), Math.Max(1, h), hit.AngleDeg, hit.Score));
            }
        }

        result.PredictedOk = result.Items.Count > 0;
        result.PredictedClass = result.Items.Count == 0 ? "NG" : result.Items.OrderByDescending(i => i.Score).First().ClassName;
    }

    private static void FillElUnsuperSeg(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var jdoc = JsonDocument.Parse(json);
                if (jdoc.RootElement.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
                    result.ElapsedMs = ems.GetDouble();
                if (jdoc.RootElement.TryGetProperty("regions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in arr.EnumerateArray())
                    {
                        double minX = Num(r, "minX", "x");
                        double minY = Num(r, "minY", "y");
                        double maxX = Num(r, "maxX");
                        double maxY = Num(r, "maxY");
                        double w = maxX >= minX ? Math.Max(1, maxX - minX + 1) : Math.Max(1, Num(r, "width", "w"));
                        double h = maxY >= minY ? Math.Max(1, maxY - minY + 1) : Math.Max(1, Num(r, "height", "h"));
                        result.Items.Add(new FactoryDetectionItem
                        {
                            ImageId = imageId,
                            NodeId = node.Id,
                            TypeId = "el-unsuper-segment",
                            ClassName = "缺陷",
                            X = minX,
                            Y = minY,
                            Width = w,
                            Height = h,
                            Area = Num(r, "area"),
                            LongSide = Num(r, "longSide"),
                            ShortSide = Num(r, "shortSide"),
                            Score = Num(r, "score")
                        });
                    }

                    bool isNg = jdoc.RootElement.TryGetProperty("isNg", out var ngEl) && ngEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? ngEl.GetBoolean()
                        : result.Items.Count > 0;
                    result.PredictedOk = !isNg;
                    result.PredictedClass = result.PredictedOk ? "OK" : "NG";
                    return;
                }
            }
            catch
            {
                // JSON 無法解析時回退讀取磁碟分數快取。
            }
        }

        var cache = session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, node.Id, imageId);
        if (cache is null)
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 非監督分割得分快取。";
            return;
        }

        result.ElapsedMs = cache.ElapsedMs;
        var doc = session.ElLightweight.LoadUnsuperSeg(project, node.Id);
        var post = ElUnsupervisedSegEngine.ApplyThresholds(cache.Scores, cache.Width, cache.Height, doc.Config);
        foreach (var region in post.Regions)
        {
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = node.Id,
                TypeId = "el-unsuper-segment",
                ClassName = "缺陷",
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

        result.PredictedOk = !post.IsNg;
        result.PredictedClass = result.PredictedOk ? "OK" : "NG";
    }

    private static void FillElClassify(OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var payload = ResolveJsonOrPredictionFile(project.RootPath, node.Id, imageId, ".elcls.json", json);
        if (string.IsNullOrWhiteSpace(payload))
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 分類結果快取。";
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
            result.ElapsedMs = ems.GetDouble();
        string className = root.TryGetProperty("className", out var cn) ? cn.GetString() ?? "" : "";
        int classId = root.TryGetProperty("classId", out var cid) && cid.TryGetInt32(out var cidVal) ? cidVal : 0;
        double score = Num(root, "score");
        bool accepted = root.TryGetProperty("accepted", out var acc) && acc.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? acc.GetBoolean()
            : true;

        if (string.IsNullOrWhiteSpace(className))
            className = $"類別{classId}";

        result.Items.Add(new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = node.Id,
            TypeId = "el-classify",
            ClassName = className,
            Score = score
        });

        result.PredictedClass = accepted ? className : "NG";
        result.PredictedOk = accepted && !string.Equals(className, "NG", StringComparison.OrdinalIgnoreCase);
    }

    private static void FillElUnsuperCls(OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var payload = ResolveJsonOrPredictionFile(project.RootPath, node.Id, imageId, ".elucls.json", json);
        if (string.IsNullOrWhiteSpace(payload))
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 非監督分類結果快取。";
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
            result.ElapsedMs = ems.GetDouble();
        double score = Num(root, "score");
        string judgment = root.TryGetProperty("judgment", out var j) ? j.GetString() ?? "" : "";
        result.PredictedClass = string.IsNullOrWhiteSpace(judgment) ? "NG" : judgment;
        result.PredictedOk = string.Equals(result.PredictedClass, "OK", StringComparison.OrdinalIgnoreCase);
        result.Items.Add(new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = node.Id,
            TypeId = "el-unsuper-classify",
            ClassName = result.PredictedClass,
            Score = score
        });
    }

    private static void FillElAnomalyCls(OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var payload = ResolveJsonOrPredictionFile(project.RootPath, node.Id, imageId, ".elanom.json", json);
        if (string.IsNullOrWhiteSpace(payload))
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 異常分類結果快取。";
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
            result.ElapsedMs = ems.GetDouble();
        double score = Num(root, "score");
        string judgment = root.TryGetProperty("judgment", out var j) ? j.GetString() ?? "" : "";
        result.PredictedClass = string.IsNullOrWhiteSpace(judgment) ? "NG" : judgment;
        result.PredictedOk = string.Equals(result.PredictedClass, "OK", StringComparison.OrdinalIgnoreCase);
        result.Items.Add(new FactoryDetectionItem
        {
            ImageId = imageId,
            NodeId = node.Id,
            TypeId = "el-anomaly-classify",
            ClassName = result.PredictedClass,
            Score = score
        });
    }

    private static void FillElOcr(OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var payload = ResolveJsonOrPredictionFile(project.RootPath, node.Id, imageId, ".elocr.json", json);
        if (string.IsNullOrWhiteSpace(payload))
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 字元識別結果快取。";
            return;
        }

        ParseJsonItems(payload, imageId, node.Id, "el-ocr", result, "chars", "boxes");
        result.PredictedOk = result.Items.Count > 0;
        result.PredictedClass = result.Items.Count == 0 ? "NG" : string.Concat(result.Items.Select(i => i.ClassName));
    }

    private static void FillElAssembly(OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result, string json)
    {
        var payload = ResolveJsonOrPredictionFile(project.RootPath, node.Id, imageId, ".elasm.json", json);
        if (string.IsNullOrWhiteSpace(payload))
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = "推理回報成功，但找不到 EL 裝配檢查結果快取。";
            return;
        }

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("elapsedMs", out var ems) && ems.ValueKind == JsonValueKind.Number)
            result.ElapsedMs = ems.GetDouble();
        if (root.TryGetProperty("boxes", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in arr.EnumerateArray())
            {
                string name = b.TryGetProperty("className", out var cn) ? cn.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(name) && b.TryGetProperty("classId", out var cid) && cid.TryGetInt32(out var cv))
                    name = $"類別{cv}";
                result.Items.Add(BoxItem(
                    imageId, node.Id, "el-assembly-check",
                    string.IsNullOrWhiteSpace(name) ? "裝配點" : name,
                    Num(b, "x"), Num(b, "y"), Math.Max(1, Num(b, "w", "width")), Math.Max(1, Num(b, "h", "height")),
                    Num(b, "angleDeg", "angle"), Num(b, "score")));
            }
        }

        bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? okEl.GetBoolean()
            : result.Items.Count > 0;
        result.PredictedOk = ok;
        result.PredictedClass = ok ? (result.Items.Count > 0 ? result.Items[0].ClassName : "OK") : "NG";
    }

    private static void FillVisionTool(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId, FactoryImageResult result)
    {
        var vt = session.VisionTools.TryLoadResult(project.RootPath, node.Id, imageId);
        if (vt is null)
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = $"推理回報成功，但找不到傳統視覺工具「{node.DisplayName}」的結果快取。";
            return;
        }

        if (!vt.Success)
        {
            result.Success = false;
            result.PredictedOk = false;
            result.Message = string.IsNullOrWhiteSpace(vt.Message) ? "傳統視覺工具執行失敗。" : vt.Message;
            return;
        }

        result.ElapsedMs = vt.ElapsedMs;

        // 區域型輸出（斑點分析、區域計算、自訂區域，以及測量附帶區域）
        foreach (var r in vt.Regions)
        {
            double w = Math.Max(1, r.Width);
            double h = Math.Max(1, r.Height);
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = node.Id,
                TypeId = node.TypeId,
                ClassName = string.IsNullOrWhiteSpace(r.ClassName) ? "區域" : r.ClassName,
                X = r.MinX,
                Y = r.MinY,
                Width = w,
                Height = h,
                AngleDeg = r.AngleDeg,
                Area = r.Area,
                LongSide = r.LongSide > 0 ? r.LongSide : Math.Max(w, h),
                ShortSide = r.ShortSide > 0 ? r.ShortSide : Math.Min(w, h),
                Score = r.Score
            });
        }

        // 測量項目
        foreach (var m in vt.Measurements)
        {
            double w = Math.Max(1, Math.Abs(m.X2 - m.X));
            double h = Math.Max(1, Math.Abs(m.Y2 - m.Y));
            result.Items.Add(new FactoryDetectionItem
            {
                ImageId = imageId,
                NodeId = node.Id,
                TypeId = node.TypeId,
                ClassName = string.IsNullOrWhiteSpace(m.Name) ? "測量" : m.Name,
                X = m.X,
                Y = m.Y,
                Width = w,
                Height = h,
                AngleDeg = m.AngleDeg,
                Area = m.Value,
                LongSide = Math.Max(w, h),
                ShortSide = Math.Min(w, h),
                Score = m.Success ? 1 : 0
            });
        }

        // 讀碼項目
        foreach (var b in vt.Barcodes)
        {
            double x = b.Points.Count > 0 ? b.Points.Min(p => p.X) : 0;
            double y = b.Points.Count > 0 ? b.Points.Min(p => p.Y) : 0;
            double w = b.Points.Count > 0 ? Math.Max(1, b.Points.Max(p => p.X) - x) : 1;
            double h = b.Points.Count > 0 ? Math.Max(1, b.Points.Max(p => p.Y) - y) : 1;
            string text = !string.IsNullOrWhiteSpace(b.Text) ? b.Text : (!string.IsNullOrWhiteSpace(b.Format) ? b.Format : "條碼");
            result.Items.Add(BoxItem(imageId, node.Id, node.TypeId, text, x, y, w, h, b.AngleDeg, 1));
        }

        switch (node.TypeId)
        {
            case ToolRegistry.ImagePreprocessTypeId:
            case ToolRegistry.CameraCalibrationTypeId:
                result.PredictedOk = true;
                result.PredictedClass = "OK";
                break;
            case ToolRegistry.BarcodeTypeId:
                result.PredictedOk = vt.Barcodes.Count > 0;
                result.PredictedClass = vt.Barcodes.Count == 0
                    ? "NG"
                    : string.Join(",", result.Items.Select(i => i.ClassName));
                break;
            case ToolRegistry.MeasurementTypeId:
                if (!string.IsNullOrWhiteSpace(vt.Judgment))
                {
                    result.PredictedOk = string.Equals(vt.Judgment, "OK", StringComparison.OrdinalIgnoreCase);
                    result.PredictedClass = vt.Judgment;
                }
                else if (vt.Measurements.Count > 0)
                {
                    result.PredictedOk = vt.Measurements.All(m => m.Success && m.WithinTolerance);
                    result.PredictedClass = result.PredictedOk ? "OK" : "NG";
                }
                else
                {
                    result.PredictedOk = true;
                    result.PredictedClass = "OK";
                }
                break;
            default:
                // blob-analysis, region-calc, custom-region
                if (!string.IsNullOrWhiteSpace(vt.Judgment))
                {
                    result.PredictedOk = string.Equals(vt.Judgment, "OK", StringComparison.OrdinalIgnoreCase);
                    result.PredictedClass = vt.Judgment;
                }
                else
                {
                    result.PredictedOk = result.Items.Count == 0;
                    result.PredictedClass = result.PredictedOk ? "OK" : result.Items[0].ClassName;
                }
                break;
        }
    }

    private static string? ResolveJsonOrPredictionFile(string projectRoot, string nodeId, string imageId, string suffix, string json)
    {
        if (!string.IsNullOrWhiteSpace(json))
            return json;
        try
        {
            var path = Path.Combine(
                projectRoot,
                StudioFormat.ModelsFolderName,
                SegmentationService.ValidateId(nodeId, "節點識別碼"),
                StudioFormat.PredictionsFolderName,
                SegmentationService.ValidateId(imageId, "影像識別碼") + suffix);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }
}
