using VzAiStudio.Core.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>外部標註工具種類。</summary>
public enum ExternalLabelingTool
{
    XAnyLabeling,
    Isat
}

/// <summary>匯出選項。</summary>
public sealed class ExternalLabelingExportOptions
{
    public ExternalLabelingTool Tool { get; set; } = ExternalLabelingTool.XAnyLabeling;
    public string OutputDirectory { get; set; } = "";
    /// <summary>true 時盡量建立符號連結，失敗則改複製。</summary>
    public bool LinkImages { get; set; }
    public bool OpenExternalTool { get; set; }
    public string? ExternalExecutablePath { get; set; }
    public CancellationToken CancellationToken { get; set; }
    public IProgress<string>? Progress { get; set; }
}

/// <summary>匯出結果。</summary>
public sealed class ExternalLabelingExportResult
{
    public string ExchangeDirectory { get; set; } = "";
    public int ImageCount { get; set; }
    public int JsonCount { get; set; }
    public int ShapeCount { get; set; }
    public bool LinkedImages { get; set; }
    public bool OpenedExternalTool { get; set; }
    public bool OpenedFolderOnly { get; set; }
    public List<string> Messages { get; } = [];

    public string Summary =>
        $"已匯出 {ImageCount} 張影像、{JsonCount} 個標註 JSON，共 {ShapeCount} 個形狀。\n交換資料夾：{ExchangeDirectory}" +
        (Messages.Count == 0 ? "" : "\n" + string.Join("\n", Messages));
}

/// <summary>匯入預覽（尚未寫入工程）。</summary>
public sealed class ExternalLabelingImportPreview
{
    public string ExchangeDirectory { get; set; } = "";
    public ExternalLabelingTool DetectedTool { get; set; }
    public int Added { get; set; }
    public int Modified { get; set; }
    public int Deleted { get; set; }
    public int Unchanged { get; set; }
    public int UnmatchedJson { get; set; }
    public int MissingImages { get; set; }
    public bool HasConflict => Modified > 0 || Deleted > 0;
    public List<string> Messages { get; } = [];
    public List<ExternalLabelingImportItem> Items { get; } = [];

    public string Summary =>
        $"新增 {Added}、修改 {Modified}、刪除 {Deleted}、未變更 {Unchanged}。" +
        (UnmatchedJson > 0 ? $" 無法對應影像的 JSON {UnmatchedJson} 個。" : "") +
        (MissingImages > 0 ? $" 缺少影像 {MissingImages} 張。" : "") +
        (Messages.Count == 0 ? "" : "\n" + string.Join("\n", Messages));
}

/// <summary>單張影像的匯入比對。</summary>
public sealed class ExternalLabelingImportItem
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string JsonPath { get; set; } = "";
    public string ChangeKind { get; set; } = "";
    public LabelmeDocument? Document { get; set; }
}

/// <summary>匯入結果。</summary>
public sealed class ExternalLabelingImportResult
{
    public string BackupDirectory { get; set; } = "";
    public int Added { get; set; }
    public int Modified { get; set; }
    public int Deleted { get; set; }
    public int Unchanged { get; set; }
    public bool Applied { get; set; }
    public string Summary { get; set; } = "";
}

/// <summary>
/// 與 X-AnyLabeling、ISAT 以檔案交換標註。不內嵌、不呼叫這兩個 GPL 工具的程式庫。
/// </summary>
public static class ExternalLabelingExchangeService
{
    public const string ManifestFileName = "vz-exchange.json";
    public const string ClassesFileName = "classes.txt";

    /// <summary>建立交換資料夾：影像、JSON、classes.txt。</summary>
    public static ExternalLabelingExportResult Export(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ExternalLabelingExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(options);
        if (node.TypeId is not ("segment" or "detection"))
            throw new StudioException("外部標註交換目前支援分割與檢測模組。");

        string dest = ExternalLabelingPaths.Normalize(options.OutputDirectory, "交換資料夾");
        Directory.CreateDirectory(dest);
        var imagesDir = options.Tool == ExternalLabelingTool.Isat ? Path.Combine(dest, "images") : dest;
        var labelsDir = options.Tool == ExternalLabelingTool.Isat ? Path.Combine(dest, "labels") : dest;
        Directory.CreateDirectory(imagesDir);
        Directory.CreateDirectory(labelsDir);

        var result = new ExternalLabelingExportResult { ExchangeDirectory = dest };
        var classNames = CollectClassNames(session, project, node);
        File.WriteAllLines(Path.Combine(dest, ClassesFileName), classNames, new UTF8Encoding(false));

        var images = FlowNodeImageScopes.ImagesFor(project, node.Id).Where(i => !i.IsMissing).ToList();
        int index = 0;
        foreach (var image in images)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            index++;
            options.Progress?.Report($"匯出 {index}／{images.Count}：{image.FileName}");

            string sourcePath = ProjectService.ResolveImagePath(project.RootPath, image);
            if (!File.Exists(sourcePath))
            {
                result.Messages.Add($"{image.FileName}：找不到影像檔，已略過。");
                continue;
            }

            string destImage = Path.Combine(imagesDir, image.FileName);
            bool linked = PlaceImage(sourcePath, destImage, options.LinkImages, result);
            if (linked)
                result.LinkedImages = true;

            int width = image.Width, height = image.Height;
            if (width <= 0 || height <= 0)
                ImageDimensionReader.TryRead(sourcePath, out width, out height);

            LabelmeDocument document;
            try
            {
                document = BuildDocument(session, project, node, image, width, height);
            }
            catch (Exception ex)
            {
                result.Messages.Add($"{image.FileName}：讀取標註失敗，已略過。{ex.Message}");
                continue;
            }

            string jsonName = Path.GetFileNameWithoutExtension(image.FileName) + ".json";
            string jsonPath = Path.Combine(labelsDir, jsonName);
            if (options.Tool == ExternalLabelingTool.Isat)
            {
                int depth = ProbeDepth(sourcePath);
                var isat = IsatJsonCodec.FromLabelme(document, imagesDir, image.FileName, depth);
                IsatJsonCodec.WriteFile(jsonPath, isat);
            }
            else
            {
                // X-AnyLabeling 預設把 JSON 與影像放在同一層，imagePath 只寫檔名。
                document.ImagePath = image.FileName;
                LabelmeJsonCodec.WriteFile(jsonPath, document);
            }

            result.ImageCount++;
            result.JsonCount++;
            result.ShapeCount += document.Shapes.Count;
        }

        WriteManifest(dest, project, node, options.Tool, result);
        session.Logs.Info($"外部標註匯出：節點 {node.DisplayName}，工具 {options.Tool}，資料夾 {dest}，影像 {result.ImageCount}。");

        if (options.OpenExternalTool)
            TryOpenExternal(options, dest, result);

        return result;
    }

    /// <summary>掃描交換資料夾，比對專案影像與既有標註，產生預覽統計。</summary>
    public static ExternalLabelingImportPreview PreviewImport(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        string exchangeDirectory,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        string root = ExternalLabelingPaths.Normalize(exchangeDirectory, "交換資料夾");
        if (!Directory.Exists(root))
            throw new StudioException($"找不到交換資料夾：{root}");

        var preview = new ExternalLabelingImportPreview { ExchangeDirectory = root };
        var jsonFiles = FindLabelFiles(root);
        preview.DetectedTool = jsonFiles.Any(f => IsatJsonCodec.LooksLikeIsat(File.ReadAllText(f)))
            ? ExternalLabelingTool.Isat
            : ExternalLabelingTool.XAnyLabeling;

        var catalog = FlowNodeImageScopes.ImagesFor(project, node.Id).ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var image in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            progress?.Report($"比對 {index}／{catalog.Count}：{image.FileName}");

            string? json = MatchJson(jsonFiles, image.FileName);
            if (json is null)
            {
                // 只有完整交換資料夾（含清單）才把缺少 JSON 視為刪除，避免誤清未匯出的影像。
                bool treatMissingAsDelete = File.Exists(Path.Combine(root, ManifestFileName));
                bool had = HasExistingAnnotation(session, project, node, image);
                if (treatMissingAsDelete && had)
                {
                    preview.Deleted++;
                    preview.Items.Add(new ExternalLabelingImportItem
                    {
                        ImageId = image.Id,
                        FileName = image.FileName,
                        ChangeKind = "刪除"
                    });
                }
                else
                {
                    preview.Unchanged++;
                }

                continue;
            }

            used.Add(json);
            LabelmeDocument document;
            try
            {
                document = ReadAny(json);
            }
            catch (Exception ex)
            {
                preview.Messages.Add($"{Path.GetFileName(json)}：無法解析。{ex.Message}");
                continue;
            }

            if (!ImageMatches(root, image, document, preview))
                continue;

            string kind = ClassifyChange(session, project, node, image, document);
            switch (kind)
            {
                case "新增": preview.Added++; break;
                case "修改": preview.Modified++; break;
                case "刪除": preview.Deleted++; break;
                default: preview.Unchanged++; break;
            }

            preview.Items.Add(new ExternalLabelingImportItem
            {
                ImageId = image.Id,
                FileName = image.FileName,
                JsonPath = json,
                ChangeKind = kind,
                Document = document
            });
        }

        preview.UnmatchedJson = jsonFiles.Count(f => !used.Contains(f));
        if (preview.UnmatchedJson > 0)
            preview.Messages.Add($"有 {preview.UnmatchedJson} 個 JSON 對不到專案影像，已略過。");
        return preview;
    }

    /// <summary>
    /// 先備份既有標註，再依預覽寫入。若有衝突且未確認，不會改任何標註。
    /// </summary>
    public static ExternalLabelingImportResult ApplyImport(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ExternalLabelingImportPreview preview,
        bool confirmConflicts,
        bool factoryMode,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        FactoryModeService.EnsureNotAnnotating(factoryMode);
        if (preview.HasConflict && !confirmConflicts)
        {
            return new ExternalLabelingImportResult
            {
                Applied = false,
                Added = preview.Added,
                Modified = preview.Modified,
                Deleted = preview.Deleted,
                Unchanged = preview.Unchanged,
                Summary = "匯入會修改或刪除既有標註，尚未確認，沒有寫入任何變更。\n" + preview.Summary
            };
        }

        string backup = BackupNodeLabels(project.RootPath, node.Id);
        session.Logs.Info($"外部標註匯入前備份：{backup}");

        int applied = 0;
        foreach (var item in preview.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"寫入 {item.FileName}（{item.ChangeKind}）");
            var image = project.Catalog.Images.FirstOrDefault(i => i.Id == item.ImageId);
            if (image is null)
                continue;

            if (item.ChangeKind == "刪除" || item.Document is null)
            {
                ClearAnnotation(session, project, node, image);
                applied++;
                continue;
            }

            if (item.ChangeKind == "未變更")
                continue;

            WriteAnnotation(session, project, node, image, item.Document);
            applied++;
        }

        session.Logs.Info($"外部標註匯入完成：節點 {node.DisplayName}，寫入 {applied} 張，備份 {backup}。");
        return new ExternalLabelingImportResult
        {
            Applied = true,
            BackupDirectory = backup,
            Added = preview.Added,
            Modified = preview.Modified,
            Deleted = preview.Deleted,
            Unchanged = preview.Unchanged,
            Summary = $"已匯入。新增 {preview.Added}、修改 {preview.Modified}、刪除 {preview.Deleted}、未變更 {preview.Unchanged}。\n備份位置：{backup}"
        };
    }

    /// <summary>只開啟資料夾，或在已設定執行檔時啟動外部程式。</summary>
    public static void TryOpenExternal(ExternalLabelingExportOptions options, string folder, ExternalLabelingExportResult result)
    {
        string? exe = options.ExternalExecutablePath;
        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = Quote(folder),
                    UseShellExecute = true,
                    WorkingDirectory = folder
                });
                result.OpenedExternalTool = true;
                result.Messages.Add("已啟動外部標註程式：" + exe);
                return;
            }
            catch (Exception ex)
            {
                result.Messages.Add("無法啟動外部標註程式，改為只開啟資料夾。" + ex.Message);
            }
        }
        else if (!string.IsNullOrWhiteSpace(exe))
        {
            result.Messages.Add("偏好設定的外部程式路徑不存在，改為只開啟資料夾：" + exe);
        }
        else
        {
            result.Messages.Add("尚未設定外部標註程式路徑，只開啟交換資料夾。");
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
            result.OpenedFolderOnly = true;
        }
        catch (Exception ex)
        {
            result.Messages.Add("無法開啟交換資料夾：" + ex.Message);
        }
    }

    private static LabelmeDocument BuildDocument(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ProjectImageRecord image,
        int width,
        int height)
    {
        List<LabelmeExportService.LabelmeShape> shapes;
        if (node.TypeId == "segment")
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            if (width <= 0 || height <= 0)
                throw new StudioException("無法取得影像尺寸。");
            var merged = session.Segmentations.LoadMergedCanvas(project.RootPath, doc, image.Id, width, height);
            shapes = LabelmeExportService.MaskToPolygons(merged.Canvas, doc.Palette);
        }
        else
        {
            shapes = DetectionShapes(session, project, node.Id, image.Id, ref width, ref height);
        }

        var document = new LabelmeDocument
        {
            Version = LabelmeExportService.LabelmeVersion,
            ImagePath = image.FileName,
            ImageWidth = width,
            ImageHeight = height
        };
        foreach (var s in shapes)
        {
            var record = new LabelmeShapeRecord
            {
                Label = s.IsHole ? s.Label + LabelmeJsonCodec.HoleLabelSuffix : s.Label,
                ShapeType = node.TypeId == "detection" ? "rectangle" : s.ShapeType,
                Points = node.TypeId == "detection" && s.Points.Count >= 2
                    ? [s.Points[0], s.Points[^1]]
                    : [.. s.Points],
                GroupId = s.GroupId,
                Description = s.IsHole ? LabelmeJsonCodec.HoleDescription : s.Description,
                Difficult = s.Difficult,
                Flags = new Dictionary<string, bool>(s.Flags, StringComparer.Ordinal)
            };
            if (s.IsHole)
                record.Flags[LabelmeJsonCodec.HoleFlagName] = true;
            document.Shapes.Add(record);
        }

        return document;
    }

    private static List<LabelmeExportService.LabelmeShape> DetectionShapes(
        StudioSession session, OpenProjectState project, string nodeId, string imageId, ref int width, ref int height)
    {
        var doc = session.Detections.LoadOrCreate(project, nodeId);
        var shapes = new List<LabelmeExportService.LabelmeShape>();
        var boxes = session.Detections.LoadBoxes(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId);
        foreach (var b in boxes)
        {
            var cls = doc.Palette.Classes.FirstOrDefault(c => c.Id == b.ClassId);
            shapes.Add(new LabelmeExportService.LabelmeShape
            {
                Label = cls?.Name ?? $"類別{b.ClassId}",
                ShapeType = "rectangle",
                Points = [(b.X, b.Y), (b.X + b.Width, b.Y + b.Height)]
            });
        }

        _ = width;
        _ = height;
        return shapes;
    }

    private static List<string> CollectClassNames(StudioSession session, OpenProjectState project, FlowNodeRecord node)
    {
        if (node.TypeId == "segment")
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            return doc.Palette.Classes.OrderBy(c => c.Id).Select(c => c.Name).ToList();
        }

        var det = session.Detections.LoadOrCreate(project, node.Id);
        return det.Palette.Classes.OrderBy(c => c.Id).Select(c => c.Name).ToList();
    }

    private static bool PlaceImage(string source, string dest, bool link, ExternalLabelingExportResult result)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (File.Exists(dest))
            File.Delete(dest);
        if (link)
        {
            try
            {
                File.CreateSymbolicLink(dest, source);
                return true;
            }
            catch (Exception ex)
            {
                result.Messages.Add($"無法建立影像連結，改為複製：{Path.GetFileName(source)}（{ex.Message}）");
            }
        }

        File.Copy(source, dest, overwrite: true);
        return false;
    }

    private static int ProbeDepth(string path)
    {
        try
        {
            if (path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
            {
                using var fs = File.OpenRead(path);
                if (fs.Length > 28)
                {
                    fs.Position = 28;
                    int bpp = fs.ReadByte() | (fs.ReadByte() << 8);
                    return bpp <= 8 ? 1 : 3;
                }
            }
        }
        catch
        {
            // 讀不到深度時用 3，ISAT 仍可靠 width／height 開啟。
        }

        return 3;
    }

    private static void WriteManifest(string dest, OpenProjectState project, FlowNodeRecord node, ExternalLabelingTool tool, ExternalLabelingExportResult result)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["format"] = "vz-external-labeling",
            ["tool"] = tool == ExternalLabelingTool.Isat ? "ISAT" : "X-AnyLabeling",
            ["project"] = project.Document.Name,
            ["nodeId"] = node.Id,
            ["nodeName"] = node.DisplayName,
            ["nodeType"] = node.TypeId,
            ["exportedUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["imageCount"] = result.ImageCount
        };
        File.WriteAllText(Path.Combine(dest, ManifestFileName), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }.WithFiniteNumbers()), new UTF8Encoding(false));
    }

    private static List<string> FindLabelFiles(string root)
    {
        var files = new List<string>();
        files.AddRange(Directory.GetFiles(root, "*.json"));
        var labels = Path.Combine(root, "labels");
        if (Directory.Exists(labels))
            files.AddRange(Directory.GetFiles(labels, "*.json"));
        return files
            .Where(f => !string.Equals(Path.GetFileName(f), ManifestFileName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? MatchJson(List<string> jsonFiles, string imageFileName)
    {
        string stem = Path.GetFileNameWithoutExtension(imageFileName);
        return jsonFiles.FirstOrDefault(f =>
            string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase));
    }

    private static LabelmeDocument ReadAny(string jsonPath)
    {
        string text = File.ReadAllText(jsonPath, Encoding.UTF8);
        if (IsatJsonCodec.LooksLikeIsat(text))
            return IsatJsonCodec.ToLabelme(IsatJsonCodec.Read(text));
        if (LabelmeJsonCodec.LooksLikeLabelme(text))
            return LabelmeJsonCodec.Read(text);
        throw new StudioException("無法辨識為 LabelMe／X-AnyLabeling 或 ISAT JSON。");
    }

    private static bool ImageMatches(string root, ProjectImageRecord image, LabelmeDocument document, ExternalLabelingImportPreview preview)
    {
        string jsonName = ExternalLabelingPaths.FileNameOf(document.ImagePath);
        if (!string.IsNullOrEmpty(jsonName) &&
            !string.Equals(jsonName, image.FileName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Path.GetFileNameWithoutExtension(jsonName), Path.GetFileNameWithoutExtension(image.FileName), StringComparison.OrdinalIgnoreCase))
        {
            preview.Messages.Add($"{image.FileName}：JSON 的 imagePath 為 {document.ImagePath}，檔名不一致，已略過。");
            preview.MissingImages++;
            return false;
        }

        if (image.Width > 0 && document.ImageWidth > 0 && image.Width != document.ImageWidth)
            preview.Messages.Add($"{image.FileName}：JSON 寬度 {document.ImageWidth} 與專案影像 {image.Width} 不同，仍嘗試匯入。");
        if (image.Height > 0 && document.ImageHeight > 0 && image.Height != document.ImageHeight)
            preview.Messages.Add($"{image.FileName}：JSON 高度 {document.ImageHeight} 與專案影像 {image.Height} 不同，仍嘗試匯入。");

        _ = root;
        return true;
    }

    private static bool HasExistingAnnotation(StudioSession session, OpenProjectState project, FlowNodeRecord node, ProjectImageRecord image)
    {
        int w = Math.Max(1, image.Width);
        int h = Math.Max(1, image.Height);
        if (node.TypeId == "segment")
        {
            var canvas = session.Segmentations.LoadCanvas(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId, w, h);
            return canvas.HasAnyDefect();
        }

        return session.Detections.LoadBoxes(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId).Count > 0;
    }

    private static string ClassifyChange(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ProjectImageRecord image,
        LabelmeDocument document)
    {
        int w = Math.Max(1, document.ImageWidth > 0 ? document.ImageWidth : image.Width);
        int h = Math.Max(1, document.ImageHeight > 0 ? document.ImageHeight : image.Height);
        var imported = ThirdPartyAnnotationImportService.FromLabelme(document);
        imported.ImageWidth = w;
        imported.ImageHeight = h;

        if (node.TypeId == "segment")
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            EnsurePalette(doc.Palette, imported);
            var existing = session.Segmentations.LoadCanvas(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId, w, h);
            var incoming = ThirdPartyAnnotationImportService.PolygonsToMask(imported, doc.Palette);
            bool had = existing.HasAnyDefect();
            bool has = incoming.HasAnyDefect();
            if (!had && !has) return "未變更";
            if (!had && has) return "新增";
            if (had && !has) return "刪除";
            return MasksEqual(existing, incoming) ? "未變更" : "修改";
        }

        var det = session.Detections.LoadOrCreate(project, node.Id);
        EnsureDetectionPalette(det, imported);
        var oldBoxes = session.Detections.LoadBoxes(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId);
        var newBoxes = BoxesFromImport(imported, det);
        if (oldBoxes.Count == 0 && newBoxes.Count == 0) return "未變更";
        if (oldBoxes.Count == 0) return "新增";
        if (newBoxes.Count == 0) return "刪除";
        return BoxesEqual(oldBoxes, newBoxes) ? "未變更" : "修改";
    }

    private static void WriteAnnotation(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ProjectImageRecord image,
        LabelmeDocument document)
    {
        int w = Math.Max(1, document.ImageWidth > 0 ? document.ImageWidth : image.Width);
        int h = Math.Max(1, document.ImageHeight > 0 ? document.ImageHeight : image.Height);
        var imported = ThirdPartyAnnotationImportService.FromLabelme(document);
        imported.ImageWidth = w;
        imported.ImageHeight = h;
        imported.ImageFileName = image.FileName;

        if (node.TypeId == "segment")
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            EnsurePalette(doc.Palette, imported);
            session.Segmentations.SaveDocument(project.RootPath, doc);
            var canvas = ThirdPartyAnnotationImportService.PolygonsToMask(imported, doc.Palette);
            session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, ViewClipBuilder.FullViewId, canvas);
            return;
        }

        var det = session.Detections.LoadOrCreate(project, node.Id);
        EnsureDetectionPalette(det, imported);
        var boxes = BoxesFromImport(imported, det);
        var ignore = session.Detections.LoadIgnore(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId, w, h);
        session.Detections.SaveView(project.RootPath, det, image.Id, ViewClipBuilder.FullViewId, w, h, boxes, ignore);
        session.Detections.SaveDocument(project.RootPath, det);
    }

    private static void ClearAnnotation(StudioSession session, OpenProjectState project, FlowNodeRecord node, ProjectImageRecord image)
    {
        int w = Math.Max(1, image.Width);
        int h = Math.Max(1, image.Height);
        if (node.TypeId == "segment")
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, ViewClipBuilder.FullViewId, new MaskCanvas(w, h));
            return;
        }

        var det = session.Detections.LoadOrCreate(project, node.Id);
        var ignore = session.Detections.LoadIgnore(project.RootPath, node.Id, image.Id, ViewClipBuilder.FullViewId, w, h);
        session.Detections.SaveView(project.RootPath, det, image.Id, ViewClipBuilder.FullViewId, w, h, [], ignore);
        session.Detections.SaveDocument(project.RootPath, det);
    }

    private static void EnsurePalette(LabelPalette palette, ThirdPartyImportResult imported)
    {
        foreach (var name in imported.Polygons.Select(p => p.Label).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (palette.Classes.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                continue;
            byte id = 1;
            var used = palette.Classes.Select(c => c.Id).ToHashSet();
            while (used.Contains(id) && id < 255)
                id++;
            palette.Classes.Add(new LabelClass { Id = id, Name = name });
        }
    }

    private static void EnsureDetectionPalette(DetectionAnnotationDocument doc, ThirdPartyImportResult imported)
    {
        foreach (var poly in imported.Polygons.Where(p => !p.IsHole))
        {
            if (doc.Palette.Classes.Any(c => string.Equals(c.Name, poly.Label, StringComparison.OrdinalIgnoreCase)))
                continue;
            byte id = 1;
            var used = doc.Palette.Classes.Select(c => c.Id).ToHashSet();
            while (used.Contains(id) && id < 255)
                id++;
            doc.Palette.Classes.Add(new DetectionLabelClass { Id = id, Name = poly.Label });
        }
    }

    private static List<DetectionBox> BoxesFromImport(ThirdPartyImportResult imported, DetectionAnnotationDocument doc)
    {
        var boxes = new List<DetectionBox>();
        foreach (var poly in imported.Polygons.Where(p => !p.IsHole))
        {
            var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, poly.Label, StringComparison.OrdinalIgnoreCase));
            byte id = cls?.Id ?? 1;
            if (poly.SourceShape is not null)
                boxes.Add(ShapeRasterizer.ToBox(poly.SourceShape, id, imported.ImageWidth, imported.ImageHeight));
            else if (poly.Points.Count > 0)
            {
                boxes.Add(ShapeRasterizer.ToBox(new LabelmeShapeRecord { Points = poly.Points, ShapeType = poly.ShapeType }, id, imported.ImageWidth, imported.ImageHeight));
            }
        }

        return boxes;
    }

    private static bool MasksEqual(MaskCanvas a, MaskCanvas b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            return false;
        for (int i = 0; i < a.Defect.Length; i++)
        {
            if (a.Defect[i] != b.Defect[i])
                return false;
        }

        return true;
    }

    private static bool BoxesEqual(List<DetectionBox> a, List<DetectionBox> b)
    {
        if (a.Count != b.Count)
            return false;
        var left = a.OrderBy(x => x.ClassId).ThenBy(x => x.X).ThenBy(x => x.Y).ToList();
        var right = b.OrderBy(x => x.ClassId).ThenBy(x => x.X).ThenBy(x => x.Y).ToList();
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i].ClassId != right[i].ClassId)
                return false;
            if (Math.Abs(left[i].X - right[i].X) > 0.01 || Math.Abs(left[i].Y - right[i].Y) > 0.01)
                return false;
            if (Math.Abs(left[i].Width - right[i].Width) > 0.01 || Math.Abs(left[i].Height - right[i].Height) > 0.01)
                return false;
        }

        return true;
    }

    private static string BackupNodeLabels(string projectRoot, string nodeId)
    {
        var source = Path.Combine(projectRoot, "labels", nodeId);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(projectRoot, "backup", $"external-labeling-{nodeId}-{stamp}");
        Directory.CreateDirectory(backup);
        if (!Directory.Exists(source))
            return backup;
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(backup, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(backup, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        return backup;
    }

    private static string Quote(string path) => "\"" + path.Replace("\"", "\\\"") + "\"";
}
