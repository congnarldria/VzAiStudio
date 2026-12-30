using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services.Export;

/// <summary>一鍵訓練包目標框架格式。</summary>
public enum DetrTrainingTarget
{
    /// <summary>RF-DETR / RF-DETR-Seg（train、valid、test 各含影像與 _annotations.coco.json，類別 ID 1 起算）。</summary>
    RfDetr,

    /// <summary>D-FINE / DEIM / RT-DETRv2 / RT-DETRv4（COCO 目錄＋custom_detection.yml，類別 ID 0 起算且 remap_mscoco_category: False）。</summary>
    DFineDeimRtDetr
}

/// <summary>一鍵匯出訓練包選項。</summary>
public sealed class DetrTrainingPackageOptions
{
    public DetrTrainingTarget Target { get; set; } = DetrTrainingTarget.RfDetr;

    /// <summary>訓練集比例（預設 0.8）。</summary>
    public double TrainRatio { get; set; } = 0.8;

    /// <summary>測試集比例（預設 0.0；RF-DETR 若為 0 會將 valid 鏡像到 test，避免官方腳本找不到 test/_annotations.coco.json）。</summary>
    public double TestRatio { get; set; } = 0.0;

    /// <summary>確定性隨機種子（預設 42）。</summary>
    public int Seed { get; set; } = 42;

    /// <summary>多邊形反柵格化保真 IoU 門檻。</summary>
    public double MinPolygonIoU { get; set; } = MaskContourTracer.DefaultMinPolygonIoU;
}

/// <summary>一鍵匯出訓練包結果。</summary>
public sealed class DetrTrainingPackageResult
{
    public DetrTrainingTarget Target { get; init; }
    public string OutputDir { get; init; } = "";
    public int TrainImageCount { get; init; }
    public int ValImageCount { get; init; }
    public int TestImageCount { get; init; }
    public int TotalAnnotations { get; init; }
    public int MissingImageCount { get; init; }
    public int NumClasses { get; init; }
    public string? GeneratedConfigPath { get; init; }
    public string Summary { get; init; } = "";
}

/// <summary>
/// 一鍵匯出 DETR 訓練包服務：將 VzAiStudio 專案影像與標註打包為可直接訓練的資料夾與設定檔。
/// 僅透過既有 API 唯讀專案標註，不更動內部存檔格式。
/// </summary>
public static class DetrTrainingPackageExportService
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>匯出指定檢測或分割模組的訓練包。</summary>
    public static DetrTrainingPackageResult Export(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        string outputDir,
        DetrTrainingPackageOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        var node = FlowGraph.FindNode(project.Flow, nodeId)
            ?? throw new StudioException($"找不到模組：{nodeId}");
        if (node.TypeId is not ("detection" or "segment"))
            throw new StudioException("一鍵匯出訓練包僅支援檢測（detection）或分割（segment）模組。");

        bool isSegmentation = node.TypeId == "segment";
        bool zeroBasedCategories = options.Target == DetrTrainingTarget.DFineDeimRtDetr;

        // 收集類別清單
        List<(byte RawId, string Name)> rawClasses;
        if (isSegmentation)
        {
            var segDoc = session.Segmentations.LoadOrCreate(project, nodeId);
            rawClasses = segDoc.Palette.Classes.OrderBy(c => c.Id).Select(c => (c.Id, c.Name)).ToList();
        }
        else
        {
            var detDoc = session.Detections.LoadOrCreate(project, nodeId);
            rawClasses = detDoc.Palette.Classes.OrderBy(c => c.Id).Select(c => (c.Id, c.Name)).ToList();
        }

        // 篩選實際找得到影像檔案的紀錄
        var validImages = new List<(ProjectImageRecord Record, string SourcePath)>();
        int missingCount = 0;
        foreach (var img in project.Catalog.Images)
        {
            string? srcPath = ResolveImageSourcePath(project.RootPath, img);
            if (srcPath is null)
            {
                missingCount++;
                continue;
            }
            validImages.Add((img, srcPath));
        }

        if (validImages.Count == 0)
            throw new StudioException("專案中沒有可匯出的實體影像檔案。");

        Directory.CreateDirectory(outputDir);

        double effectiveTestRatio = options.Target == DetrTrainingTarget.RfDetr ? options.TestRatio : 0.0;
        var split = DatasetSplitter.Split(
            validImages,
            x => x.Record.Id,
            options.TrainRatio,
            effectiveTestRatio,
            options.Seed);

        var catIdMap = MultiFormatAnnotationExportService.BuildCategoryIdMap(
            rawClasses.Select(c => c.RawId),
            zeroBasedCategories);

        var categories = rawClasses.Select(c => new CategoryEntry(catIdMap[c.RawId], c.Name)).ToList();

        int totalAnns = 0;
        string? configPath = null;
        int testImageCount = split.Test.Count;

        if (options.Target == DetrTrainingTarget.RfDetr)
        {
            // RF-DETR 標準結構：train/, valid/, test/ 各含影像＋_annotations.coco.json
            string trainDir = Path.Combine(outputDir, "train");
            string validDir = Path.Combine(outputDir, "valid");
            string testDir = Path.Combine(outputDir, "test");

            totalAnns += WriteSplit(session, project, nodeId, isSegmentation, split.Train, trainDir,
                Path.Combine(trainDir, "_annotations.coco.json"), categories, catIdMap, zeroBasedCategories, options.MinPolygonIoU);
            totalAnns += WriteSplit(session, project, nodeId, isSegmentation, split.Val, validDir,
                Path.Combine(validDir, "_annotations.coco.json"), categories, catIdMap, zeroBasedCategories, options.MinPolygonIoU);

            var testSource = split.Test.Count > 0 ? split.Test : split.Val;
            testImageCount = testSource.Count;
            WriteSplit(session, project, nodeId, isSegmentation, testSource, testDir,
                Path.Combine(testDir, "_annotations.coco.json"), categories, catIdMap, zeroBasedCategories, options.MinPolygonIoU);

            WriteDatasetInfoJson(
                Path.Combine(outputDir, "dataset_info.json"),
                options,
                node.TypeId,
                categories,
                split.Train.Count,
                split.Val.Count,
                testImageCount,
                split.Test.Count == 0);
        }
        else
        {
            // D-FINE / DEIM / RT-DETRv2 / RT-DETRv4 標準 COCO 結構＋custom_detection.yml
            string trainImgDir = Path.Combine(outputDir, "images", "train");
            string valImgDir = Path.Combine(outputDir, "images", "val");
            string annDir = Path.Combine(outputDir, "annotations");
            string cfgDir = Path.Combine(outputDir, "configs");
            Directory.CreateDirectory(annDir);
            Directory.CreateDirectory(cfgDir);

            string trainJson = Path.Combine(annDir, "instances_train.json");
            string valJson = Path.Combine(annDir, "instances_val.json");

            totalAnns += WriteSplit(session, project, nodeId, isSegmentation, split.Train, trainImgDir,
                trainJson, categories, catIdMap, zeroBasedCategories, options.MinPolygonIoU);
            totalAnns += WriteSplit(session, project, nodeId, isSegmentation, split.Val, valImgDir,
                valJson, categories, catIdMap, zeroBasedCategories, options.MinPolygonIoU);

            configPath = Path.Combine(cfgDir, "custom_detection.yml");
            File.WriteAllText(
                configPath,
                BuildDFineDeimRtDetrConfigYaml(outputDir, categories.Count),
                Utf8NoBom);

            WriteDatasetInfoJson(
                Path.Combine(cfgDir, "dataset_info.json"),
                options,
                node.TypeId,
                categories,
                split.Train.Count,
                split.Val.Count,
                0,
                mirroredTestFromVal: false);
        }

        string targetLabel = options.Target == DetrTrainingTarget.RfDetr
            ? "RF-DETR"
            : "D-FINE / DEIM / RT-DETR";

        string summary = $"已匯出 {targetLabel} 訓練包（類別 {categories.Count}、訓練 {split.Train.Count} 張、驗證 {split.Val.Count} 張"
            + (options.Target == DetrTrainingTarget.RfDetr ? $"、測試 {testImageCount} 張" : "")
            + $"、標註 {totalAnns} 筆"
            + (missingCount > 0 ? $"，略過缺檔 {missingCount} 張" : "")
            + "）。";

        return new DetrTrainingPackageResult
        {
            Target = options.Target,
            OutputDir = outputDir,
            TrainImageCount = split.Train.Count,
            ValImageCount = split.Val.Count,
            TestImageCount = testImageCount,
            TotalAnnotations = totalAnns,
            MissingImageCount = missingCount,
            NumClasses = categories.Count,
            GeneratedConfigPath = configPath,
            Summary = summary
        };
    }

    /// <summary>產生相容 D-FINE、DEIM、RT-DETRv2、RT-DETRv4 的自訂資料集 YAML 設定檔。</summary>
    public static string BuildDFineDeimRtDetrConfigYaml(string datasetRootDir, int numClasses)
    {
        string normalizedRoot = Path.GetFullPath(datasetRootDir).Replace('\\', '/').TrimEnd('/');
        int safeClasses = Math.Max(1, numClasses);
        var sb = new StringBuilder();
        sb.AppendLine("# 由 VzAiStudio 一鍵匯出，適用於 D-FINE / DEIM / RT-DETRv2 / RT-DETRv4");
        sb.AppendLine("# 類別 ID 為 0 起算（0 .. num_classes-1），因此 remap_mscoco_category 必須為 False");
        sb.AppendLine("task: detection");
        sb.AppendLine();
        sb.AppendLine("evaluator:");
        sb.AppendLine("  type: CocoEvaluator");
        sb.AppendLine("  iou_types: ['bbox', ]");
        sb.AppendLine();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "num_classes: {0}", safeClasses));
        sb.AppendLine("remap_mscoco_category: False");
        sb.AppendLine();
        sb.AppendLine("train_dataloader:");
        sb.AppendLine("  type: DataLoader");
        sb.AppendLine("  dataset:");
        sb.AppendLine("    type: CocoDetection");
        sb.AppendLine($"    img_folder: {normalizedRoot}/images/train");
        sb.AppendLine($"    ann_file: {normalizedRoot}/annotations/instances_train.json");
        sb.AppendLine("    return_masks: False");
        sb.AppendLine("    transforms:");
        sb.AppendLine("      type: Compose");
        sb.AppendLine("      ops: ~");
        sb.AppendLine("  shuffle: True");
        sb.AppendLine("  num_workers: 4");
        sb.AppendLine("  drop_last: True");
        sb.AppendLine("  collate_fn:");
        sb.AppendLine("    type: BatchImageCollateFunction");
        sb.AppendLine();
        sb.AppendLine("val_dataloader:");
        sb.AppendLine("  type: DataLoader");
        sb.AppendLine("  dataset:");
        sb.AppendLine("    type: CocoDetection");
        sb.AppendLine($"    img_folder: {normalizedRoot}/images/val");
        sb.AppendLine($"    ann_file: {normalizedRoot}/annotations/instances_val.json");
        sb.AppendLine("    return_masks: False");
        sb.AppendLine("    transforms:");
        sb.AppendLine("      type: Compose");
        sb.AppendLine("      ops: ~");
        sb.AppendLine("  shuffle: False");
        sb.AppendLine("  num_workers: 4");
        sb.AppendLine("  drop_last: False");
        sb.AppendLine("  collate_fn:");
        sb.AppendLine("    type: BatchImageCollateFunction");
        return sb.ToString();
    }

    private static int WriteSplit(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        bool isSegmentation,
        List<(ProjectImageRecord Record, string SourcePath)> items,
        string imageOutputDir,
        string annotationJsonPath,
        List<CategoryEntry> categories,
        Dictionary<byte, int> catIdMap,
        bool zeroBasedCategories,
        double minPolygonIoU)
    {
        Directory.CreateDirectory(imageOutputDir);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var images = new List<object>(items.Count);
        var annotations = new List<object>();

        int imageIndex = 1;
        int annIndex = 1;

        foreach (var (record, srcPath) in items)
        {
            string outFileName = MakeUniqueFileName(record.FileName, record.Id, usedNames);
            string destPath = Path.Combine(imageOutputDir, outFileName);
            File.Copy(srcPath, destPath, overwrite: true);

            int w = Math.Max(1, record.Width);
            int h = Math.Max(1, record.Height);
            images.Add(new
            {
                id = imageIndex,
                file_name = outFileName,
                width = w,
                height = h
            });

            if (isSegmentation)
            {
                var canvas = session.Segmentations.LoadCanvas(project.RootPath, nodeId, record.Id, ViewClipBuilder.FullViewId, w, h);
                var maskBytes = new byte[w * h];
                for (int i = 0; i < maskBytes.Length; i++)
                    maskBytes[i] = (byte)Math.Clamp((int)canvas.Defect[i], 0, 255);

                var comps = MaskContourTracer.TraceLabelMask(maskBytes, w, h, minPolygonIoU);
                foreach (var comp in comps)
                {
                    int mappedCatId = EnsureCategory(comp.ClassId, categories, catIdMap, zeroBasedCategories);
                    object segmentation = (comp.UseRleFallback && comp.Rle is not null)
                        ? new { size = comp.Rle.Size, counts = comp.Rle.Counts }
                        : comp.OuterPolygons;

                    annotations.Add(new
                    {
                        id = annIndex++,
                        image_id = imageIndex,
                        category_id = mappedCatId,
                        bbox = new[] { comp.BboxX, comp.BboxY, comp.BboxWidth, comp.BboxHeight },
                        area = (double)comp.PixelArea,
                        iscrowd = 0,
                        segmentation
                    });
                }
            }
            else
            {
                var boxes = session.Detections.LoadBoxes(project.RootPath, nodeId, record.Id, ViewClipBuilder.FullViewId);
                foreach (var box in boxes)
                {
                    int mappedCatId = EnsureCategory(box.ClassId, categories, catIdMap, zeroBasedCategories);
                    annotations.Add(new
                    {
                        id = annIndex++,
                        image_id = imageIndex,
                        category_id = mappedCatId,
                        bbox = new[] { box.X, box.Y, box.Width, box.Height },
                        area = box.Area,
                        iscrowd = 0
                    });
                }
            }

            imageIndex++;
        }

        var coco = new
        {
            info = new
            {
                description = $"VzAiStudio 訓練包（{project.Document.Name}）",
                version = "1.0"
            },
            licenses = Array.Empty<object>(),
            images,
            annotations,
            categories = categories.Select(c => new { id = c.Id, name = c.Name, supercategory = "defect" }).ToList()
        };

        Directory.CreateDirectory(Path.GetDirectoryName(annotationJsonPath)!);
        File.WriteAllText(
            annotationJsonPath,
            JsonSerializer.Serialize(coco, MultiFormatAnnotationExportService.JsonOptions),
            Utf8NoBom);

        return annotations.Count;
    }

    private static int EnsureCategory(
        byte rawClassId,
        List<CategoryEntry> categories,
        Dictionary<byte, int> catIdMap,
        bool zeroBased)
    {
        if (catIdMap.TryGetValue(rawClassId, out int existing))
            return existing;

        int nextId = zeroBased ? categories.Count : categories.Count + 1;
        catIdMap[rawClassId] = nextId;
        categories.Add(new CategoryEntry(nextId, $"類別{rawClassId}"));
        return nextId;
    }

    private static string? ResolveImageSourcePath(string projectRoot, ProjectImageRecord img)
    {
        if (!string.IsNullOrWhiteSpace(img.RelativePath))
        {
            string rel = Path.Combine(projectRoot, img.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(rel))
                return rel;
        }

        if (!string.IsNullOrWhiteSpace(img.FileName))
        {
            string fallback = Path.Combine(projectRoot, "images", img.FileName);
            if (File.Exists(fallback))
                return fallback;
        }

        if (!string.IsNullOrWhiteSpace(img.OriginalSourcePath) && File.Exists(img.OriginalSourcePath))
            return img.OriginalSourcePath;

        return null;
    }

    private static string MakeUniqueFileName(string fileName, string imageId, HashSet<string> usedNames)
    {
        string safe = string.IsNullOrWhiteSpace(fileName) ? imageId + ".png" : Path.GetFileName(fileName);
        if (usedNames.Add(safe))
            return safe;

        string stem = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        string candidate = $"{stem}_{imageId[..Math.Min(8, imageId.Length)]}{ext}";
        int suffix = 2;
        while (!usedNames.Add(candidate))
            candidate = $"{stem}_{suffix++}{ext}";
        return candidate;
    }

    private static void WriteDatasetInfoJson(
        string path,
        DetrTrainingPackageOptions options,
        string moduleType,
        List<CategoryEntry> categories,
        int trainCount,
        int valCount,
        int testCount,
        bool mirroredTestFromVal)
    {
        var meta = new
        {
            target = options.Target.ToString(),
            module_type = moduleType,
            train_ratio = options.TrainRatio,
            test_ratio = options.TestRatio,
            seed = options.Seed,
            counts = new { train = trainCount, val = valCount, test = testCount },
            test_mirrored_from_val = mirroredTestFromVal,
            category_id_base = options.Target == DetrTrainingTarget.DFineDeimRtDetr ? 0 : 1,
            remap_mscoco_category = false,
            categories = categories.Select(c => new { id = c.Id, name = c.Name }).ToList()
        };
        File.WriteAllText(path, JsonSerializer.Serialize(meta, MultiFormatAnnotationExportService.JsonOptions), Utf8NoBom);
    }

    private sealed record CategoryEntry(int Id, string Name);
}
