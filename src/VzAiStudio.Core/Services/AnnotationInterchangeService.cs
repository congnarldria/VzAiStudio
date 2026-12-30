using VzAiStudio.Core.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Services;

/// <summary>批量標註匯入／匯出結果。</summary>
public sealed class AnnotationInterchangeResult
{
    /// <summary>處理的檔案數。</summary>
    public int FileCount { get; set; }

    /// <summary>寫入或讀回的標註數。</summary>
    public int AnnotationCount { get; set; }

    /// <summary>繁中摘要。</summary>
    public string Summary { get; set; } = "";
}

/// <summary>
/// 批量標註互通：分割 Mask PNG、檢測 YOLO、檢測／分割 COCO，支援往返。
/// 全程 UTF-8，不依賴 WPF 或 System.Drawing。
/// </summary>
public static class AnnotationInterchangeService
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }.WithFiniteNumbers();

    /// <summary>匯出分割模組每張圖的 Mask PNG（像素值＝類別編號）。</summary>
    public static AnnotationInterchangeResult ExportMaskPng(StudioSession session, OpenProjectState project, string nodeId, string outputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(outputDir);
        var doc = session.Segmentations.LoadOrCreate(project, nodeId);
        int files = 0, pixels = 0;
        foreach (var image in project.Catalog.Images)
        {
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var canvas = session.Segmentations.LoadCanvas(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            var gray = new byte[w * h];
            for (int i = 0; i < gray.Length; i++)
                gray[i] = (byte)Math.Clamp((int)canvas.Defect[i], 0, 255);
            string name = Path.GetFileNameWithoutExtension(image.FileName) + ".png";
            GrayPngCodec.Write(Path.Combine(outputDir, name), w, h, gray);
            files++;
            pixels += gray.Count(v => v != 0);
        }

        _ = doc;
        return new AnnotationInterchangeResult
        {
            FileCount = files,
            AnnotationCount = pixels,
            Summary = $"已匯出 {files} 張 Mask PNG。"
        };
    }

    /// <summary>從 Mask PNG 資料夾匯入分割標註。</summary>
    public static AnnotationInterchangeResult ImportMaskPng(StudioSession session, OpenProjectState project, string nodeId, string inputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        if (!Directory.Exists(inputDir))
            throw new StudioException($"找不到 Mask PNG 資料夾：{inputDir}");

        var doc = session.Segmentations.LoadOrCreate(project, nodeId);
        int files = 0, pixels = 0;
        foreach (var image in project.Catalog.Images)
        {
            string stem = Path.GetFileNameWithoutExtension(image.FileName);
            string? path = Directory.GetFiles(inputDir, stem + ".png").FirstOrDefault()
                ?? Directory.GetFiles(inputDir, stem + ".PNG").FirstOrDefault();
            if (path is null)
                continue;

            var decoded = StudioImageCodec.DecodeFile(path);
            int w = Math.Max(1, image.Width > 0 ? image.Width : decoded.Width);
            int h = Math.Max(1, image.Height > 0 ? image.Height : decoded.Height);
            if (decoded.Width != w || decoded.Height != h)
                throw new StudioException($"Mask PNG「{Path.GetFileName(path)}」尺寸 {decoded.Width}×{decoded.Height} 與影像 {w}×{h} 不一致。");

            var canvas = session.Segmentations.LoadCanvas(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            var gray = decoded.Buffer.ToGrayscaleBytes();
            for (int i = 0; i < canvas.Defect.Length && i < gray.Length; i++)
            {
                canvas.Defect[i] = gray[i];
                if (gray[i] != 0)
                    pixels++;
            }

            session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, ViewClipBuilder.FullViewId, canvas);
            files++;
        }

        return new AnnotationInterchangeResult
        {
            FileCount = files,
            AnnotationCount = pixels,
            Summary = $"已匯入 {files} 張 Mask PNG。"
        };
    }

    /// <summary>匯出檢測 YOLO 標註（每張圖一個 txt，另寫 classes.txt）。</summary>
    public static AnnotationInterchangeResult ExportYolo(StudioSession session, OpenProjectState project, string nodeId, string outputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(outputDir);
        var doc = session.Detections.LoadOrCreate(project, nodeId);
        var classes = doc.Palette.Classes.OrderBy(c => c.Id).ToList();
        File.WriteAllLines(Path.Combine(outputDir, "classes.txt"), classes.Select(c => c.Name), new UTF8Encoding(false));

        int files = 0, boxes = 0;
        foreach (var image in project.Catalog.Images)
        {
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var list = session.Detections.LoadBoxes(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId);
            var sb = new StringBuilder();
            foreach (var box in list)
            {
                int cls = Math.Max(0, classes.FindIndex(c => c.Id == box.ClassId));
                double cx = (box.X + box.Width * 0.5) / w;
                double cy = (box.Y + box.Height * 0.5) / h;
                double nw = box.Width / w;
                double nh = box.Height / h;
                sb.Append(cls.ToString(CultureInfo.InvariantCulture)).Append(' ')
                    .Append(cx.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ')
                    .Append(cy.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ')
                    .Append(nw.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ')
                    .Append(nh.ToString("0.######", CultureInfo.InvariantCulture)).Append('\n');
                boxes++;
            }

            File.WriteAllText(Path.Combine(outputDir, Path.GetFileNameWithoutExtension(image.FileName) + ".txt"), sb.ToString(), new UTF8Encoding(false));
            files++;
        }

        return new AnnotationInterchangeResult
        {
            FileCount = files,
            AnnotationCount = boxes,
            Summary = $"已匯出 {files} 個 YOLO 標註檔，共 {boxes} 個框。"
        };
    }

    /// <summary>匯入 YOLO 標註。</summary>
    public static AnnotationInterchangeResult ImportYolo(StudioSession session, OpenProjectState project, string nodeId, string inputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        if (!Directory.Exists(inputDir))
            throw new StudioException($"找不到 YOLO 資料夾：{inputDir}");

        var doc = session.Detections.LoadOrCreate(project, nodeId);
        var classNames = File.Exists(Path.Combine(inputDir, "classes.txt"))
            ? File.ReadAllLines(Path.Combine(inputDir, "classes.txt"), Encoding.UTF8)
            : [];
        EnsureDetectionClasses(doc, classNames);

        int files = 0, boxes = 0;
        foreach (var image in project.Catalog.Images)
        {
            string txt = Path.Combine(inputDir, Path.GetFileNameWithoutExtension(image.FileName) + ".txt");
            if (!File.Exists(txt))
                continue;
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var list = new List<DetectionBox>();
            foreach (var line in File.ReadAllLines(txt, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                    continue;
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5)
                    continue;
                int cls = int.Parse(parts[0], CultureInfo.InvariantCulture);
                double cx = double.Parse(parts[1], CultureInfo.InvariantCulture);
                double cy = double.Parse(parts[2], CultureInfo.InvariantCulture);
                double nw = double.Parse(parts[3], CultureInfo.InvariantCulture);
                double nh = double.Parse(parts[4], CultureInfo.InvariantCulture);
                byte classId = ResolveDetectionClassId(doc, classNames, cls);
                double bw = nw * w;
                double bh = nh * h;
                list.Add(new DetectionBox
                {
                    ClassId = classId,
                    X = cx * w - bw * 0.5,
                    Y = cy * h - bh * 0.5,
                    Width = bw,
                    Height = bh
                });
                boxes++;
            }

            var ignore = session.Detections.LoadIgnore(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            session.Detections.SaveView(project.RootPath, doc, image.Id, ViewClipBuilder.FullViewId, w, h, list, ignore);
            files++;
        }

        session.Detections.SaveDocument(project.RootPath, doc);
        return new AnnotationInterchangeResult
        {
            FileCount = files,
            AnnotationCount = boxes,
            Summary = $"已匯入 {files} 個 YOLO 標註檔，共 {boxes} 個框。"
        };
    }

    /// <summary>匯出檢測 COCO instances.json。</summary>
    public static AnnotationInterchangeResult ExportCoco(StudioSession session, OpenProjectState project, string nodeId, string outputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(outputDir);
        var doc = session.Detections.LoadOrCreate(project, nodeId);
        var images = new List<object>();
        var annotations = new List<object>();
        var categories = doc.Palette.Classes.Select(c => new { id = (int)c.Id, name = c.Name, supercategory = "defect" }).ToList();
        int imageIndex = 1, annIndex = 1;
        foreach (var image in project.Catalog.Images)
        {
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            images.Add(new { id = imageIndex, file_name = image.FileName, width = w, height = h, vz_image_id = image.Id });
            foreach (var box in session.Detections.LoadBoxes(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId))
            {
                annotations.Add(new
                {
                    id = annIndex++,
                    image_id = imageIndex,
                    category_id = (int)box.ClassId,
                    bbox = new[] { box.X, box.Y, box.Width, box.Height },
                    area = box.Area,
                    iscrowd = 0
                });
            }

            imageIndex++;
        }

        var coco = new { images, annotations, categories };
        File.WriteAllText(Path.Combine(outputDir, "instances.json"), JsonSerializer.Serialize(coco, JsonOptions), new UTF8Encoding(false));
        return new AnnotationInterchangeResult
        {
            FileCount = 1,
            AnnotationCount = annotations.Count,
            Summary = $"已匯出 COCO instances.json，共 {annotations.Count} 個標註。"
        };
    }

    /// <summary>匯入檢測 COCO instances.json。</summary>
    public static AnnotationInterchangeResult ImportCoco(StudioSession session, OpenProjectState project, string nodeId, string jsonPath)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        if (!File.Exists(jsonPath))
            throw new StudioException($"找不到 COCO 檔：{jsonPath}");

        using var docJson = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
        var root = docJson.RootElement;
        var doc = session.Detections.LoadOrCreate(project, nodeId);
        if (root.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            foreach (var cat in cats.EnumerateArray())
            {
                int id = cat.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                string name = cat.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? $"類別{id}" : $"類別{id}";
                if (id <= 0 || id > 255)
                    continue;
                if (doc.Palette.Classes.All(c => c.Id != id))
                    doc.Palette.Classes.Add(new DetectionLabelClass { Id = (byte)id, Name = name });
            }
        }

        var imageMap = new Dictionary<int, (string FileName, int Width, int Height)>();
        if (root.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var img in imagesEl.EnumerateArray())
            {
                int id = img.GetProperty("id").GetInt32();
                string fileName = img.TryGetProperty("file_name", out var fn) ? fn.GetString() ?? "" : "";
                int w = img.TryGetProperty("width", out var wv) ? wv.GetInt32() : 0;
                int h = img.TryGetProperty("height", out var hv) ? hv.GetInt32() : 0;
                imageMap[id] = (fileName, w, h);
            }
        }

        var boxesByImage = new Dictionary<string, List<DetectionBox>>(StringComparer.OrdinalIgnoreCase);
        int annCount = 0;
        if (root.TryGetProperty("annotations", out var anns) && anns.ValueKind == JsonValueKind.Array)
        {
            foreach (var ann in anns.EnumerateArray())
            {
                int imageId = ann.GetProperty("image_id").GetInt32();
                if (!imageMap.TryGetValue(imageId, out var meta))
                    continue;
                var catalog = project.Catalog.Images.FirstOrDefault(i =>
                    string.Equals(i.FileName, meta.FileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileNameWithoutExtension(i.FileName), Path.GetFileNameWithoutExtension(meta.FileName), StringComparison.OrdinalIgnoreCase));
                if (catalog is null)
                    continue;
                if (!ann.TryGetProperty("bbox", out var bbox) || bbox.GetArrayLength() < 4)
                    continue;
                if (!boxesByImage.TryGetValue(catalog.Id, out var list))
                {
                    list = [];
                    boxesByImage[catalog.Id] = list;
                }

                list.Add(new DetectionBox
                {
                    ClassId = (byte)Math.Clamp(ann.TryGetProperty("category_id", out var cid) ? cid.GetInt32() : 1, 1, 255),
                    X = bbox[0].GetDouble(),
                    Y = bbox[1].GetDouble(),
                    Width = bbox[2].GetDouble(),
                    Height = bbox[3].GetDouble()
                });
                annCount++;
            }
        }

        int files = 0;
        foreach (var image in project.Catalog.Images)
        {
            if (!boxesByImage.TryGetValue(image.Id, out var list))
                continue;
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var ignore = session.Detections.LoadIgnore(project.RootPath, nodeId, image.Id, ViewClipBuilder.FullViewId, w, h);
            session.Detections.SaveView(project.RootPath, doc, image.Id, ViewClipBuilder.FullViewId, w, h, list, ignore);
            files++;
        }

        session.Detections.SaveDocument(project.RootPath, doc);
        return new AnnotationInterchangeResult
        {
            FileCount = files,
            AnnotationCount = annCount,
            Summary = $"已匯入 COCO 標註 {annCount} 筆，寫入 {files} 張影像。"
        };
    }

    private static void EnsureDetectionClasses(DetectionAnnotationDocument doc, IReadOnlyList<string> classNames)
    {
        for (int i = 0; i < classNames.Count; i++)
        {
            string name = classNames[i].Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;
            byte id = (byte)Math.Clamp(i + 1, 1, 255);
            if (doc.Palette.Classes.All(c => c.Id != id))
                doc.Palette.Classes.Add(new DetectionLabelClass { Id = id, Name = name });
        }
    }

    private static byte ResolveDetectionClassId(DetectionAnnotationDocument doc, IReadOnlyList<string> classNames, int yoloIndex)
    {
        if (yoloIndex >= 0 && yoloIndex < classNames.Count)
        {
            var match = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, classNames[yoloIndex], StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match.Id;
        }

        return (byte)Math.Clamp(yoloIndex + 1, 1, 255);
    }
}
