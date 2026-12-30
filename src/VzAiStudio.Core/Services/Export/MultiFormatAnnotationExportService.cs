using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services.Export;

/// <summary>多格式標註匯出支援的目標格式。</summary>
public enum AnnotationExportFormat
{
    /// <summary>COCO 檢測（沿用 AnnotationInterchangeService.ExportCoco）。</summary>
    CocoDetection,

    /// <summary>COCO 分割（Mask PNG 轉高精度多邊形，孔洞或失真時自動降級 COCO RLE）。</summary>
    CocoSegmentation,

    /// <summary>YOLO 檢測（沿用 AnnotationInterchangeService.ExportYolo）。</summary>
    YoloDetection,

    /// <summary>YOLO 分割（每張圖 txt 多邊形正規化座標＋classes.txt）。</summary>
    YoloSegmentation,

    /// <summary>分割 Mask PNG（沿用 AnnotationInterchangeService.ExportMaskPng）。</summary>
    MaskPng
}

/// <summary>多格式標註匯出詳細結果。</summary>
public sealed class MultiFormatExportResult
{
    public AnnotationExportFormat Format { get; init; }
    public int FileCount { get; init; }
    public int AnnotationCount { get; init; }
    public int PolygonAnnotationCount { get; init; }
    public int RleFallbackCount { get; init; }
    public double MinVerifiedIoU { get; init; } = 1.0;
    public string OutputPath { get; init; } = "";
    public string Summary { get; init; } = "";
}

/// <summary>
/// 多格式標註匯出服務：
/// - COCO 檢測、YOLO 檢測、Mask PNG 直接沿用既有 <see cref="AnnotationInterchangeService"/>；
/// - 新增 COCO 分割（Mask 轉無失真多邊形／RLE 保底）與 YOLO-Seg 多邊形匯出。
/// </summary>
public static class MultiFormatAnnotationExportService
{
    internal static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }.WithFiniteNumbers();

    /// <summary>依指定格式匯出模組標註。</summary>
    public static MultiFormatExportResult Export(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        AnnotationExportFormat format,
        string outputDir,
        double minPolygonIoU = MaskContourTracer.DefaultMinPolygonIoU)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);

        return format switch
        {
            AnnotationExportFormat.CocoDetection => WrapExisting(
                format, outputDir, AnnotationInterchangeService.ExportCoco(session, project, nodeId, outputDir)),
            AnnotationExportFormat.YoloDetection => WrapExisting(
                format, outputDir, AnnotationInterchangeService.ExportYolo(session, project, nodeId, outputDir)),
            AnnotationExportFormat.MaskPng => WrapExisting(
                format, outputDir, AnnotationInterchangeService.ExportMaskPng(session, project, nodeId, outputDir)),
            AnnotationExportFormat.CocoSegmentation => ExportCocoSegmentation(
                session, project, nodeId, outputDir, minPolygonIoU),
            AnnotationExportFormat.YoloSegmentation => ExportYoloSegmentation(
                session, project, nodeId, outputDir),
            _ => throw new StudioException($"不支援的匯出格式：{format}")
        };
    }

    private static MultiFormatExportResult WrapExisting(
        AnnotationExportFormat format,
        string outputDir,
        AnnotationInterchangeResult raw) => new()
        {
            Format = format,
            FileCount = raw.FileCount,
            AnnotationCount = raw.AnnotationCount,
            OutputPath = outputDir,
            Summary = raw.Summary
        };

    /// <summary>匯出分割模組為 COCO 分割 JSON（instances_segmentation.json）。</summary>
    public static MultiFormatExportResult ExportCocoSegmentation(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        string outputDir,
        double minPolygonIoU = MaskContourTracer.DefaultMinPolygonIoU,
        string fileName = "instances_segmentation.json",
        bool zeroBasedCategoryIds = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(outputDir);

        var doc = session.Segmentations.LoadOrCreate(project, nodeId);
        var classes = doc.Palette.Classes.OrderBy(c => c.Id).ToList();
        var classIdMap = BuildCategoryIdMap(classes.Select(c => c.Id), zeroBasedCategoryIds);

        var categories = classes.Select(c => new
        {
            id = classIdMap[c.Id],
            name = c.Name,
            supercategory = "defect"
        }).ToList();

        var images = new List<object>();
        var annotations = new List<object>();

        int imageIndex = 1, annIndex = 1;
        int polyCount = 0, rleCount = 0;
        double minIoU = 1.0;

        foreach (var image in project.Catalog.Images)
        {
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            images.Add(new
            {
                id = imageIndex,
                file_name = image.FileName,
                width = w,
                height = h,
                vz_image_id = image.Id
            });

            var canvas = session.Segmentations.LoadCanvas(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            var maskBytes = new byte[w * h];
            for (int i = 0; i < maskBytes.Length; i++)
                maskBytes[i] = (byte)Math.Clamp((int)canvas.Defect[i], 0, 255);

            var components = MaskContourTracer.TraceLabelMask(maskBytes, w, h, minPolygonIoU);
            foreach (var comp in components)
            {
                if (!classIdMap.TryGetValue(comp.ClassId, out int mappedCatId))
                {
                    mappedCatId = zeroBasedCategoryIds ? categories.Count : categories.Count + 1;
                    classIdMap[comp.ClassId] = mappedCatId;
                    categories.Add(new { id = mappedCatId, name = $"類別{comp.ClassId}", supercategory = "defect" });
                }

                if (comp.VerifiedIoU < minIoU)
                    minIoU = comp.VerifiedIoU;

                object segmentation;
                if (comp.UseRleFallback && comp.Rle is not null)
                {
                    rleCount++;
                    segmentation = new { size = comp.Rle.Size, counts = comp.Rle.Counts };
                }
                else
                {
                    polyCount++;
                    segmentation = comp.OuterPolygons;
                }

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

            imageIndex++;
        }

        var coco = new
        {
            info = new
            {
                description = $"VzAiStudio 分割標註匯出（{project.Document.Name}）",
                version = "1.0"
            },
            licenses = Array.Empty<object>(),
            images,
            annotations,
            categories
        };

        string outPath = Path.Combine(outputDir, fileName);
        File.WriteAllText(outPath, JsonSerializer.Serialize(coco, JsonOptions), new UTF8Encoding(false));

        return new MultiFormatExportResult
        {
            Format = AnnotationExportFormat.CocoSegmentation,
            FileCount = 1,
            AnnotationCount = annotations.Count,
            PolygonAnnotationCount = polyCount,
            RleFallbackCount = rleCount,
            MinVerifiedIoU = minIoU,
            OutputPath = outPath,
            Summary = $"已匯出 COCO 分割 {fileName}，共 {annotations.Count} 個實例（多邊形 {polyCount}、RLE 保底 {rleCount}，最低驗證 IoU {minIoU:0.####}）。"
        };
    }

    /// <summary>匯出分割模組為 YOLO-Seg 多邊形標註（每張圖一個 txt，另寫 classes.txt）。</summary>
    public static MultiFormatExportResult ExportYoloSegmentation(
        StudioSession session,
        OpenProjectState project,
        string nodeId,
        string outputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(outputDir);

        var doc = session.Segmentations.LoadOrCreate(project, nodeId);
        var classes = doc.Palette.Classes.OrderBy(c => c.Id).ToList();
        File.WriteAllLines(Path.Combine(outputDir, "classes.txt"), classes.Select(c => c.Name), new UTF8Encoding(false));

        int files = 0, instances = 0;
        foreach (var image in project.Catalog.Images)
        {
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var canvas = session.Segmentations.LoadCanvas(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            var maskBytes = new byte[w * h];
            for (int i = 0; i < maskBytes.Length; i++)
                maskBytes[i] = (byte)Math.Clamp((int)canvas.Defect[i], 0, 255);

            var lines = FormatYoloSegmentationLines(maskBytes, w, h, classes.Select(c => c.Id).ToList());
            File.WriteAllLines(
                Path.Combine(outputDir, Path.GetFileNameWithoutExtension(image.FileName) + ".txt"),
                lines,
                new UTF8Encoding(false));
            files++;
            instances += lines.Count;
        }

        return new MultiFormatExportResult
        {
            Format = AnnotationExportFormat.YoloSegmentation,
            FileCount = files,
            AnnotationCount = instances,
            PolygonAnnotationCount = instances,
            OutputPath = outputDir,
            Summary = $"已匯出 {files} 個 YOLO-Seg 標註檔，共 {instances} 個多邊形實例。"
        };
    }

    /// <summary>純邏輯：將單張類別遮罩轉為 YOLO-Seg 正規化多邊形文字行。</summary>
    public static List<string> FormatYoloSegmentationLines(
        ReadOnlySpan<byte> labelMask,
        int width,
        int height,
        IReadOnlyList<byte> orderedClassIds)
    {
        var components = MaskContourTracer.TraceLabelMask(labelMask, width, height);
        var lines = new List<string>();
        var sb = new StringBuilder();

        foreach (var comp in components)
        {
            int clsIdx = -1;
            for (int i = 0; i < orderedClassIds.Count; i++)
            {
                if (orderedClassIds[i] == comp.ClassId)
                {
                    clsIdx = i;
                    break;
                }
            }
            if (clsIdx < 0)
                clsIdx = Math.Max(0, comp.ClassId - 1);

            foreach (var poly in comp.OuterPolygons)
            {
                if (poly.Length < 6)
                    continue;
                sb.Clear();
                sb.Append(clsIdx.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < poly.Length; i += 2)
                {
                    double nx = Math.Clamp(poly[i] / width, 0.0, 1.0);
                    double ny = Math.Clamp(poly[i + 1] / height, 0.0, 1.0);
                    sb.Append(' ').Append(nx.ToString("0.######", CultureInfo.InvariantCulture));
                    sb.Append(' ').Append(ny.ToString("0.######", CultureInfo.InvariantCulture));
                }
                lines.Add(sb.ToString());
            }
        }

        return lines;
    }

    internal static Dictionary<byte, int> BuildCategoryIdMap(IEnumerable<byte> orderedClassIds, bool zeroBased)
    {
        var map = new Dictionary<byte, int>();
        int next = zeroBased ? 0 : 1;
        foreach (byte id in orderedClassIds.Distinct().OrderBy(v => v))
            map[id] = next++;
        return map;
    }
}
