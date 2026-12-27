using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Services;

/// <summary>舊版 aqlabel 目錄匯入選項。</summary>
public sealed class AqlabelImportOptions
{
    /// <summary>含 source 與 label 同層資料夾的根目錄（也可直接選 source 或 label 資料夾，會自動找同層）。</summary>
    public string RootDirectory { get; set; } = "";
    /// <summary>目標模組節點；空白時使用輸入節點後的第一個模組。</summary>
    public string? TargetNodeId { get; set; }
    /// <summary>是否透過目標模組前置的視圖轉換器套用預設視圖。</summary>
    public bool ApplyViewConverter { get; set; } = true;
}

/// <summary>單一檔案的處理紀錄。</summary>
public sealed class AqlabelImportItem
{
    public string SourceFile { get; set; } = "";
    public string LabelFile { get; set; } = "";
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>舊版 aqlabel 目錄匯入摘要。</summary>
public sealed class AqlabelImportResult
{
    public string TargetNodeId { get; set; } = "";
    public string TargetModuleName { get; set; } = "";
    public string TargetTypeId { get; set; } = "";
    public int ImagesImported { get; set; }
    public int ImagesAlreadyInProject { get; set; }
    public int LabelsWritten { get; set; }
    public int ImagesWithoutLabel { get; set; }
    public int Skipped { get; set; }
    public int ViewConverterAppliedImages { get; set; }
    public string ViewConverterNote { get; set; } = "";
    public List<AqlabelImportItem> Items { get; } = new();
    public List<string> Messages { get; } = new();

    public string Summary
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"目標模組：{TargetModuleName}（{TargetTypeId}）");
            sb.AppendLine($"影像：新匯入 {ImagesImported} 張，專案中已存在 {ImagesAlreadyInProject} 張。");
            sb.AppendLine($"標注：成功寫入 {LabelsWritten} 張；沒有對應標注檔 {ImagesWithoutLabel} 張；略過 {Skipped} 項。");
            if (!string.IsNullOrWhiteSpace(ViewConverterNote))
                sb.AppendLine("視圖轉換器：" + ViewConverterNote);
            var skipped = Items.Where(i => i.Status == "略過").ToList();
            if (skipped.Count > 0)
            {
                sb.AppendLine("略過明細：");
                foreach (var s in skipped.Take(30))
                    sb.AppendLine($"• {(string.IsNullOrWhiteSpace(s.LabelFile) ? s.SourceFile : s.LabelFile)}：{s.Reason}");
                if (skipped.Count > 30)
                    sb.AppendLine($"…其餘 {skipped.Count - 30} 項請見完整紀錄。");
            }

            foreach (var m in Messages)
                sb.AppendLine(m);
            return sb.ToString().TrimEnd();
        }
    }
}

/// <summary>
/// 舊版 aqlabel 目錄匯入：依 BOT交接計劃.md 文字規格，source 與 label 為同層資料夾，
/// 影像匯入專案圖庫，標注寫入輸入節點後的第一個模組，並可經前置視圖轉換器套用預設視圖。
/// 只支援標準影像與常見公開標注格式（遮罩 PNG／BMP、Labelme 或多邊形／框 JSON、LabelImg XML、簡單文字標注）；
/// 不讀取、不解析阿丘專有二進位格式（例如 .aqlabel），遇到時誠實略過並記錄原因。
/// </summary>
public sealed class AqlabelImportService
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"];
    private static readonly string[] MaskExtensions = [".png", ".bmp"];
    private static readonly string[] TextExtensions = [".txt", ".csv"];

    private readonly StudioSession _session;

    public AqlabelImportService(StudioSession session) => _session = session;

    /// <summary>找出輸入節點後的第一個模組（沿流程邊往下，略過視圖轉換器）。</summary>
    public static FlowNodeRecord? FindDefaultTarget(FlowDocument flow)
    {
        var input = FlowGraph.FindInputNode(flow);
        if (input is null)
            return null;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { input.Id };
        var queue = new Queue<string>();
        queue.Enqueue(input.Id);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var edge in FlowGraph.Outgoing(flow, cur))
            {
                if (!visited.Add(edge.ToNodeId))
                    continue;
                var node = FlowGraph.FindNode(flow, edge.ToNodeId);
                if (node is null)
                    continue;
                if (!string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                    return node;
                queue.Enqueue(node.Id);
            }
        }

        return null;
    }

    /// <summary>解析根目錄，回傳 source 與 label 資料夾路徑。</summary>
    public static (string Source, string Label) ResolveFolders(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new StudioException($"找不到資料夾：{root}");
        var full = Path.GetFullPath(root);
        string? FindChild(string parent, string name) =>
            Directory.Exists(parent)
                ? Directory.GetDirectories(parent).FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase))
                : null;

        var source = FindChild(full, "source");
        var label = FindChild(full, "label");
        if (source is not null && label is not null)
            return (source, label);

        // 使用者若直接選了 source 或 label，改從上一層尋找同層資料夾。
        var leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var parentDir = Path.GetDirectoryName(full);
        if (parentDir is not null && (string.Equals(leaf, "source", StringComparison.OrdinalIgnoreCase) || string.Equals(leaf, "label", StringComparison.OrdinalIgnoreCase)))
        {
            source = FindChild(parentDir, "source");
            label = FindChild(parentDir, "label");
            if (source is not null && label is not null)
                return (source, label);
        }

        throw new StudioException("所選資料夾內找不到同層的 source 與 label 資料夾。請選擇同時包含 source 與 label 的根目錄。");
    }

    public AqlabelImportResult Import(OpenProjectState project, AqlabelImportOptions options, bool factoryMode)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);
        FactoryModeService.EnsureNotAnnotating(factoryMode);
        var (sourceDir, labelDir) = ResolveFolders(options.RootDirectory);

        FlowNodeRecord? target = string.IsNullOrWhiteSpace(options.TargetNodeId)
            ? FindDefaultTarget(project.Flow)
            : FlowGraph.FindNode(project.Flow, options.TargetNodeId);
        if (target is null)
            throw new StudioException("找不到目標模組。請先在輸入節點後加入模組，或選擇目標模組。");
        if (target.TypeId is ToolRegistry.InputTypeId or ToolRegistry.ViewConverterTypeId)
            throw new StudioException("目標必須是可標注的模組，不能是輸入節點或視圖轉換器。");

        var result = new AqlabelImportResult
        {
            TargetNodeId = target.Id,
            TargetModuleName = target.DisplayName,
            TargetTypeId = target.TypeId
        };

        var sourceFiles = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var labelFiles = Directory.GetFiles(labelDir, "*", SearchOption.AllDirectories);

        // 以相對路徑（不含副檔名）對應，其次以純檔名對應。
        var labelsByRelative = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var labelsByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var lf in labelFiles)
        {
            var rel = Path.ChangeExtension(Path.GetRelativePath(labelDir, lf), null).Replace('\\', '/');
            Add(labelsByRelative, rel, lf);
            Add(labelsByStem, Path.GetFileNameWithoutExtension(lf), lf);
        }

        // 先匯入影像。
        var imageSources = new List<string>();
        foreach (var file in sourceFiles)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ImageExtensions.Contains(ext))
            {
                imageSources.Add(file);
            }
            else
            {
                result.Skipped++;
                result.Items.Add(new AqlabelImportItem { SourceFile = Path.GetFileName(file), Status = "略過", Reason = $"source 內的「{ext}」不是支援的影像格式（支援 png／jpg／jpeg／bmp／tif／tiff）。" });
            }
        }

        var importedBySource = new Dictionary<string, ProjectImageRecord>(StringComparer.OrdinalIgnoreCase);
        if (imageSources.Count > 0)
        {
            var before = project.Catalog.Images.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var importResult = _session.Imports.ImportFiles(project, imageSources, ImportConflictPolicy.Rename);
            result.Messages.AddRange(importResult.Messages.Where(m => m.Contains("改名") || m.Contains("不支援")));
            foreach (var src in imageSources)
            {
                var fullSrc = Path.GetFullPath(src);
                var rec = project.Catalog.Images.FirstOrDefault(i =>
                    !string.IsNullOrWhiteSpace(i.OriginalSourcePath) &&
                    string.Equals(SafeFull(i.OriginalSourcePath!), fullSrc, StringComparison.OrdinalIgnoreCase));
                if (rec is null)
                {
                    // 內容重複時會沿用既有影像：以內容雜湊對應。
                    try
                    {
                        var hash = IO.FileHash.ComputeSha256(fullSrc);
                        rec = project.Catalog.Images.FirstOrDefault(i => string.Equals(i.ContentHash, hash, StringComparison.OrdinalIgnoreCase));
                    }
                    catch
                    {
                        // 無法計算雜湊時視為未匯入。
                    }
                }

                if (rec is null)
                {
                    result.Skipped++;
                    result.Items.Add(new AqlabelImportItem { SourceFile = Path.GetFileName(src), Status = "略過", Reason = "影像未能匯入專案圖庫。" });
                    continue;
                }

                importedBySource[src] = rec;
                if (before.Contains(rec.Id))
                    result.ImagesAlreadyInProject++;
                else
                    result.ImagesImported++;
            }
        }

        // 視圖轉換器：先替匯入影像建立預設視圖並套用，之後標注才知道要寫入哪個視圖。
        var viewBySourceImage = new Dictionary<string, (string ViewId, ViewItem? View)>(StringComparer.OrdinalIgnoreCase);
        string? vcId = options.ApplyViewConverter ? UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, target.Id) : null;
        if (options.ApplyViewConverter)
        {
            if (vcId is null)
            {
                result.ViewConverterNote = "目標模組前方沒有視圖轉換器，標注寫入整張圖（full）。";
            }
            else
            {
                ApplyDefaultViews(project, vcId, importedBySource.Values.DistinctBy(i => i.Id).ToList(), result);
            }
        }
        else
        {
            result.ViewConverterNote = "未勾選套用視圖轉換器，標注寫入整張圖（full）。";
        }

        foreach (var src in imageSources)
        {
            if (!importedBySource.TryGetValue(src, out var image))
                continue;
            var item = new AqlabelImportItem { SourceFile = Path.GetRelativePath(sourceDir, src) };
            result.Items.Add(item);

            var rel = Path.ChangeExtension(Path.GetRelativePath(sourceDir, src), null).Replace('\\', '/');
            List<string>? candidates = null;
            if (!labelsByRelative.TryGetValue(rel, out candidates))
                labelsByStem.TryGetValue(Path.GetFileNameWithoutExtension(src), out candidates);
            if (candidates is null || candidates.Count == 0)
            {
                item.Status = "無標注";
                item.Reason = "label 內沒有同名標注檔，只匯入影像。";
                result.ImagesWithoutLabel++;
                continue;
            }

            var parsed = TryParseLabels(candidates, src, item);
            if (parsed is null)
            {
                item.Status = "略過";
                result.Skipped++;
                continue;
            }

            item.LabelFile = Path.GetFileName(parsed.Value.Path);
            try
            {
                var (viewId, view) = ResolveTargetView(project, target, image, vcId);
                int written = WriteAnnotation(project, target, image, parsed.Value.Label, viewId, view);
                if (written < 0)
                {
                    item.Status = "略過";
                    item.Reason = $"目標模組類型「{target.TypeId}」目前不支援寫入此類標注。";
                    result.Skipped++;
                    continue;
                }

                item.Status = "成功";
                item.Reason = $"已寫入 {written} 筆標注（視圖 {viewId}，格式：{parsed.Value.Label.FormatName}）。";
                result.LabelsWritten++;
            }
            catch (Exception ex)
            {
                item.Status = "略過";
                item.Reason = "寫入標注失敗：" + ex.Message;
                result.Skipped++;
            }
        }

        // label 內沒有對應影像的標注檔也列出。
        var imageStems = imageSources.Select(s => Path.GetFileNameWithoutExtension(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var lf in labelFiles)
        {
            if (!imageStems.Contains(Path.GetFileNameWithoutExtension(lf)))
            {
                result.Skipped++;
                result.Items.Add(new AqlabelImportItem { LabelFile = Path.GetRelativePath(labelDir, lf), Status = "略過", Reason = "source 內沒有同名影像。" });
            }
        }

        return result;
    }

    private static void Add(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<string>();
        list.Add(value);
    }

    private static string SafeFull(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private void ApplyDefaultViews(OpenProjectState project, string vcId, List<ProjectImageRecord> images, AqlabelImportResult result)
    {
        var doc = _session.ViewConverters.LoadOrCreate(project, vcId);
        var editor = new ViewConverterEditorState(doc);
        int count = 0;
        foreach (var image in images)
        {
            int w = image.Width, h = image.Height;
            if (w <= 0 || h <= 0)
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (File.Exists(path))
                    ImageDimensionReader.TryRead(path, out w, out h);
            }

            if (w <= 0 || h <= 0)
            {
                result.Messages.Add($"{image.FileName}：無法取得尺寸，未替它建立視圖轉換器預設視圖。");
                continue;
            }

            editor.EnsureImages([(image.Id, w, h)]);
            count++;
        }

        // 套用：保留其他影像既有的已套用快照，只更新本次匯入影像，避免影響先前已套用的結果。
        var importedIds = images.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = doc.Applied
            ? doc.LastApplied.Where(s => !importedIds.Contains(s.ImageId)).ToList()
            : new List<AppliedViewSnapshot>();
        foreach (var image in images)
        {
            if (!doc.Images.TryGetValue(image.Id, out var state))
                continue;
            kept.Add(new AppliedViewSnapshot { ImageId = image.Id, Views = state.Views.Select(v => v.Clone()).ToList() });
        }

        doc.LastApplied = kept;
        doc.Applied = true;
        _session.ViewConverters.Save(project.RootPath, doc);
        result.ViewConverterAppliedImages = count;
        result.ViewConverterNote = $"已透過前置視圖轉換器替 {count} 張匯入影像套用視圖（新影像使用預設視圖；既有影像保留原視圖設定）。";
    }

    private (string ViewId, ViewItem? View) ResolveTargetView(OpenProjectState project, FlowNodeRecord target, ProjectImageRecord image, string? vcId)
    {
        if (vcId is null)
            return (ViewClipBuilder.FullViewId, null);
        var targets = UpstreamViewResolver.ResolveExecutionTargets(project.Flow, target.Id, image.Id, id => _session.ViewConverters.PeekOrDefault(project.RootPath, id));
        var first = targets.FirstOrDefault(t => t.View is not null);
        return first is null ? (ViewClipBuilder.FullViewId, null) : (first.ViewId, first.View);
    }

    // ───────────── 標注解析 ─────────────

    private sealed class ParsedLabel
    {
        public string FormatName { get; set; } = "";
        public List<ThirdPartyPolygon> Polygons { get; } = new();
        public List<(string Label, double X, double Y, double W, double H)> Boxes { get; } = new();
        public List<(string Label, double X, double Y)> Points { get; } = new();
        /// <summary>遮罩圖：每像素類別值（0 為背景）。</summary>
        public ushort[]? Mask { get; set; }
        public int MaskWidth { get; set; }
        public int MaskHeight { get; set; }
        /// <summary>整張影像的分類標籤（文字標注只有類別名稱時）。</summary>
        public string? ImageClass { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private static (string Path, ParsedLabel Label)? TryParseLabels(List<string> candidates, string sourceImage, AqlabelImportItem item)
    {
        var reasons = new List<string>();
        // 優先順序：JSON、XML、文字、遮罩圖，最後才是其他格式。
        var ordered = candidates.OrderBy(c => Path.GetExtension(c).ToLowerInvariant() switch
        {
            ".json" => 0,
            ".xml" => 1,
            ".txt" or ".csv" => 2,
            ".png" or ".bmp" => 3,
            _ => 4
        }).ToList();

        foreach (var path in ordered)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            try
            {
                if (ext == ".json")
                    return (path, ParseJson(path));
                if (ext == ".xml")
                    return (path, ParseXml(path));
                if (TextExtensions.Contains(ext))
                    return (path, ParseText(path));
                if (MaskExtensions.Contains(ext))
                    return (path, ParseMask(path));
                reasons.Add(DescribeUnsupported(path));
            }
            catch (Exception ex)
            {
                reasons.Add($"{Path.GetFileName(path)} 解析失敗：{ex.Message}");
            }
        }

        item.Reason = string.Join("；", reasons);
        return null;
    }

    private static string DescribeUnsupported(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        byte[] head;
        try
        {
            using var fs = File.OpenRead(path);
            head = new byte[Math.Min(64, (int)Math.Min(fs.Length, 64))];
            fs.ReadExactly(head);
        }
        catch
        {
            head = [];
        }

        bool binary = head.Any(b => b == 0) || (head.Length > 0 && head.Count(b => b < 9 || (b > 13 && b < 32)) > head.Length / 4);
        if (ext == ".aqlabel")
            return $"{Path.GetFileName(path)}：.aqlabel 是阿丘專有格式，VzAiStudio 不讀取、不解析專有格式，已略過。請改用遮罩 PNG／BMP、Labelme JSON、LabelImg XML 或文字標注。";
        return $"{Path.GetFileName(path)}：不支援的標注格式「{ext}」{(binary ? "（內容為二進位）" : "")}，已略過。";
    }

    private static ParsedLabel ParseJson(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var label = new ParsedLabel { FormatName = "JSON" };
        if (root.ValueKind == JsonValueKind.Object)
        {
            label.Width = GetInt(root, "imageWidth", "width");
            label.Height = GetInt(root, "imageHeight", "height");
            if (root.TryGetProperty("shapes", out var shapes) && shapes.ValueKind == JsonValueKind.Array)
            {
                label.FormatName = "Labelme JSON";
                foreach (var shape in shapes.EnumerateArray())
                {
                    var name = shape.TryGetProperty("label", out var lb) && lb.ValueKind == JsonValueKind.String ? lb.GetString() ?? "object" : "object";
                    var type = shape.TryGetProperty("shape_type", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() ?? "polygon" : "polygon";
                    var pts = ReadPoints(shape, "points");
                    if (pts.Count == 0)
                        continue;
                    if (string.Equals(type, "rectangle", StringComparison.OrdinalIgnoreCase) && pts.Count >= 2)
                        label.Boxes.Add((name, Math.Min(pts[0].X, pts[1].X), Math.Min(pts[0].Y, pts[1].Y), Math.Abs(pts[1].X - pts[0].X), Math.Abs(pts[1].Y - pts[0].Y)));
                    else if (string.Equals(type, "circle", StringComparison.OrdinalIgnoreCase) && pts.Count >= 2)
                    {
                        double r = Math.Sqrt(Math.Pow(pts[1].X - pts[0].X, 2) + Math.Pow(pts[1].Y - pts[0].Y, 2));
                        label.Polygons.Add(new ThirdPartyPolygon { Label = name, Points = CirclePoints(pts[0].X, pts[0].Y, r) });
                        label.Boxes.Add((name, pts[0].X - r, pts[0].Y - r, 2 * r, 2 * r));
                    }
                    else if (string.Equals(type, "point", StringComparison.OrdinalIgnoreCase))
                        label.Points.Add((name, pts[0].X, pts[0].Y));
                    else
                    {
                        label.Polygons.Add(new ThirdPartyPolygon { Label = name, Points = pts });
                        AddBoundsBox(label, name, pts);
                    }
                }

                return label;
            }

            if (root.TryGetProperty("class", out var cls) || root.TryGetProperty("category", out cls) || root.TryGetProperty("label", out cls))
            {
                if (cls.ValueKind == JsonValueKind.String && !root.TryGetProperty("boxes", out _) && !root.TryGetProperty("polygons", out _))
                {
                    label.ImageClass = cls.GetString();
                    label.FormatName = "分類 JSON";
                    return label;
                }
            }

            bool found = false;
            if (root.TryGetProperty("polygons", out var polys) && polys.ValueKind == JsonValueKind.Array)
            {
                found = true;
                label.FormatName = "多邊形 JSON";
                foreach (var p in polys.EnumerateArray())
                {
                    var name = ReadName(p);
                    var pts = p.ValueKind == JsonValueKind.Array ? ReadPointArray(p) : ReadPoints(p, "points");
                    if (pts.Count < 3) continue;
                    label.Polygons.Add(new ThirdPartyPolygon { Label = name, Points = pts });
                    AddBoundsBox(label, name, pts);
                }
            }

            if (root.TryGetProperty("boxes", out var boxes) || root.TryGetProperty("objects", out boxes) || root.TryGetProperty("annotations", out boxes))
            {
                if (boxes.ValueKind == JsonValueKind.Array)
                {
                    found = true;
                    label.FormatName = "框 JSON";
                    foreach (var b in boxes.EnumerateArray())
                        ReadBoxElement(label, b);
                }
            }

            if (root.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.Array)
            {
                found = true;
                foreach (var p in points.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.Object)
                        label.Points.Add((ReadName(p), GetDouble(p, "x"), GetDouble(p, "y")));
                }
            }

            if (!found)
                throw new StudioException("JSON 內找不到 shapes、polygons、boxes 或分類標籤。");
            return label;
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            label.FormatName = "框 JSON 陣列";
            foreach (var b in root.EnumerateArray())
                ReadBoxElement(label, b);
            return label;
        }

        throw new StudioException("JSON 格式無法辨識。");
    }

    private static void ReadBoxElement(ParsedLabel label, JsonElement b)
    {
        if (b.ValueKind == JsonValueKind.Array && b.GetArrayLength() >= 4)
        {
            double bx = b[0].GetDouble(), by = b[1].GetDouble(), bw = b[2].GetDouble(), bh = b[3].GetDouble();
            label.Boxes.Add(("object", bx, by, bw, bh));
            return;
        }

        if (b.ValueKind != JsonValueKind.Object)
            return;
        var name = ReadName(b);
        if (b.TryGetProperty("points", out _))
        {
            var pts = ReadPoints(b, "points");
            if (pts.Count >= 2)
            {
                label.Polygons.Add(new ThirdPartyPolygon { Label = name, Points = pts });
                AddBoundsBox(label, name, pts);
            }

            return;
        }

        if (b.TryGetProperty("bbox", out var bbox) && bbox.ValueKind == JsonValueKind.Array && bbox.GetArrayLength() >= 4)
        {
            label.Boxes.Add((name, bbox[0].GetDouble(), bbox[1].GetDouble(), bbox[2].GetDouble(), bbox[3].GetDouble()));
            return;
        }

        double x = GetDouble(b, "x", "xmin");
        double y = GetDouble(b, "y", "ymin");
        double w = b.TryGetProperty("width", out var ww) && ww.ValueKind == JsonValueKind.Number ? ww.GetDouble() : GetDouble(b, "xmax") - x;
        double h = b.TryGetProperty("height", out var hh) && hh.ValueKind == JsonValueKind.Number ? hh.GetDouble() : GetDouble(b, "ymax") - y;
        label.Boxes.Add((name, x, y, w, h));
    }

    private static string ReadName(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return "object";
        foreach (var key in new[] { "label", "name", "class", "category" })
            if (e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "object";
        return "object";
    }

    private static ParsedLabel ParseXml(string path)
    {
        var xml = XDocument.Load(path);
        var root = xml.Root ?? throw new StudioException("XML 缺少根節點。");
        var label = new ParsedLabel { FormatName = "LabelImg XML" };
        label.Width = ParseInt(root.Element("size")?.Element("width")?.Value);
        label.Height = ParseInt(root.Element("size")?.Element("height")?.Value);
        foreach (var obj in root.Elements("object"))
        {
            var name = obj.Element("name")?.Value ?? "object";
            var box = obj.Element("bndbox");
            if (box is not null)
            {
                double xmin = ParseDouble(box.Element("xmin")?.Value);
                double ymin = ParseDouble(box.Element("ymin")?.Value);
                double xmax = ParseDouble(box.Element("xmax")?.Value);
                double ymax = ParseDouble(box.Element("ymax")?.Value);
                label.Boxes.Add((name, xmin, ymin, xmax - xmin, ymax - ymin));
                continue;
            }

            var poly = obj.Element("polygon");
            if (poly is not null)
            {
                var pts = new List<(double X, double Y)>();
                foreach (var pt in poly.Elements("pt"))
                    pts.Add((ParseDouble(pt.Element("x")?.Value), ParseDouble(pt.Element("y")?.Value)));
                if (pts.Count >= 3)
                {
                    label.Polygons.Add(new ThirdPartyPolygon { Label = name, Points = pts });
                    AddBoundsBox(label, name, pts);
                }
            }
        }

        return label;
    }

    /// <summary>
    /// 文字標注：每行一筆。支援
    /// 「類別 x y w h」（像素框）、「類別,x,y,w,h」、「polygon 類別 x1 y1 x2 y2 …」、
    /// 「point 類別 x y」，以及只有類別名稱的分類標注。
    /// 若座標全部介於 0～1 且提供影像尺寸，視為 YOLO 正規化「類別 cx cy w h」。
    /// </summary>
    private static ParsedLabel ParseText(string path)
    {
        var label = new ParsedLabel { FormatName = "文字標注" };
        var lines = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        foreach (var line in lines)
        {
            var parts = line.Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1)
            {
                label.ImageClass = parts[0];
                continue;
            }

            if (string.Equals(parts[0], "polygon", StringComparison.OrdinalIgnoreCase) && parts.Length >= 8)
            {
                var pts = new List<(double X, double Y)>();
                for (int i = 2; i + 1 < parts.Length; i += 2)
                    pts.Add((ParseDouble(parts[i]), ParseDouble(parts[i + 1])));
                label.Polygons.Add(new ThirdPartyPolygon { Label = parts[1], Points = pts });
                AddBoundsBox(label, parts[1], pts);
                continue;
            }

            if (string.Equals(parts[0], "point", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
            {
                label.Points.Add((parts[1], ParseDouble(parts[2]), ParseDouble(parts[3])));
                continue;
            }

            if (parts.Length >= 5 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                label.Boxes.Add((parts[0], ParseDouble(parts[1]), ParseDouble(parts[2]), ParseDouble(parts[3]), ParseDouble(parts[4])));
                label.Boxes[^1] = (label.Boxes[^1].Label, label.Boxes[^1].X, label.Boxes[^1].Y, label.Boxes[^1].W, label.Boxes[^1].H);
                continue;
            }

            if (parts.Length == 5 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                // 無類別名稱：x y w h？不支援，記錄。
                throw new StudioException($"無法辨識的文字標注行：{line}");
            }

            throw new StudioException($"無法辨識的文字標注行：{line}");
        }

        return label;
    }

    private static ParsedLabel ParseMask(string path)
    {
        var decoded = StudioImageCodec.DecodeFile(path);
        int w = decoded.Width, h = decoded.Height;
        var mask = new ushort[w * h];
        var colorMap = new Dictionary<int, ushort>();
        ushort next = 1;
        for (int i = 0; i < w * h; i++)
        {
            byte r = decoded.Rgb[i * 3], g = decoded.Rgb[i * 3 + 1], b = decoded.Rgb[i * 3 + 2];
            if (r == 0 && g == 0 && b == 0)
                continue;
            if (r == g && g == b && r < 255)
            {
                // 索引式灰階遮罩：像素值即類別編號。
                mask[i] = r;
                continue;
            }

            int key = (r << 16) | (g << 8) | b;
            if (!colorMap.TryGetValue(key, out var id))
            {
                id = next++;
                colorMap[key] = id;
            }

            mask[i] = id;
        }

        return new ParsedLabel { FormatName = "遮罩圖", Mask = mask, MaskWidth = w, MaskHeight = h, Width = w, Height = h };
    }

    // ───────────── 寫入標注 ─────────────

    /// <summary>回傳寫入筆數；目標模組不支援時回傳 -1。</summary>
    private int WriteAnnotation(OpenProjectState project, FlowNodeRecord target, ProjectImageRecord image, ParsedLabel label, string viewId, ViewItem? view)
    {
        int imgW = image.Width, imgH = image.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            var p = ProjectService.ResolveImagePath(project.RootPath, image);
            if (File.Exists(p))
                ImageDimensionReader.TryRead(p, out imgW, out imgH);
        }

        if (imgW <= 0 || imgH <= 0)
        {
            imgW = Math.Max(1, label.Width);
            imgH = Math.Max(1, label.Height);
        }

        var (viewW, viewH) = view is null ? (imgW, imgH) : ViewImageCropper.GetOutputSize(view);
        bool segCoords = target.TypeId == "segment";

        switch (target.TypeId)
        {
            case "segment":
            {
                var doc = _session.Segmentations.LoadOrCreate(project, target.Id);
                var canvas = new MaskCanvas(imgW, imgH);
                int count = 0;
                if (label.Mask is not null)
                {
                    if (label.MaskWidth != imgW || label.MaskHeight != imgH)
                        throw new StudioException($"遮罩尺寸 {label.MaskWidth}×{label.MaskHeight} 與影像 {imgW}×{imgH} 不符。");
                    for (int i = 0; i < canvas.Defect.Length; i++)
                    {
                        if (label.Mask[i] == 0) continue;
                        byte id = ResolveSegClass(doc.Palette, null, label.Mask[i]);
                        canvas.Defect[i] = id;
                        count++;
                    }

                    count = count > 0 ? 1 : 0;
                }
                else
                {
                    foreach (var poly in label.Polygons)
                    {
                        byte id = ResolveSegClass(doc.Palette, poly.Label, 0);
                        FillPolygon(canvas, poly.Points, id);
                        count++;
                    }

                    if (label.Polygons.Count == 0)
                    {
                        foreach (var b in label.Boxes)
                        {
                            byte id = ResolveSegClass(doc.Palette, b.Label, 0);
                            FillPolygon(canvas, [(b.X, b.Y), (b.X + b.W, b.Y), (b.X + b.W, b.Y + b.H), (b.X, b.Y + b.H)], id);
                            count++;
                        }
                    }

                    if (count == 0 && label.ImageClass is not null && !IsOkName(label.ImageClass))
                        throw new StudioException($"分割模組無法把整張分類標籤「{label.ImageClass}」轉成區域標注。");
                }

                // 分割遮罩以原圖座標保存；寫入目標視圖分頁。
                _session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, viewId, canvas,
                    count == 0 ? SegmentationImageStatus.Ok : null);
                return count;
            }

            case "detection":
            {
                var doc = _session.Detections.LoadOrCreate(project, target.Id);
                var boxes = new List<DetectionBox>();
                foreach (var b in AllBoxes(label, imgW, imgH))
                {
                    var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, b.Label, StringComparison.OrdinalIgnoreCase))
                              ?? DetectionPaletteService.Add(doc.Palette, string.IsNullOrWhiteSpace(b.Label) ? "目標" : b.Label);
                    var m = MapBoxToView(view, b.X, b.Y, b.W, b.H);
                    boxes.Add(new DetectionBox { ClassId = cls.Id, X = m.X, Y = m.Y, Width = Math.Max(1, m.W), Height = Math.Max(1, m.H) });
                }

                _session.Detections.SaveView(project.RootPath, doc, image.Id, viewId, viewW, viewH, boxes, new byte[viewW * viewH]);
                return boxes.Count;
            }

            case "vlm-detection":
            {
                var doc = _session.VlmDetections.LoadOrCreate(project, target.Id);
                var boxes = new List<VlmBox>();
                foreach (var b in AllBoxes(label, imgW, imgH))
                {
                    var m = MapBoxToView(view, b.X, b.Y, b.W, b.H);
                    boxes.Add(new VlmBox { ClassId = 1, ClassName = b.Label, X = m.X, Y = m.Y, Width = Math.Max(1, m.W), Height = Math.Max(1, m.H) });
                }

                _session.VlmDetections.SaveView(project.RootPath, doc, image.Id, viewId, viewW, viewH, boxes, new byte[viewW * viewH]);
                return boxes.Count;
            }

            case "ocr":
            {
                var doc = _session.Ocrs.LoadOrCreate(project, target.Id);
                var boxes = new List<OcrCharBox>();
                foreach (var b in AllBoxes(label, imgW, imgH))
                {
                    var m = MapBoxToView(view, b.X, b.Y, b.W, b.H);
                    boxes.Add(new OcrCharBox { ClassId = doc.Palette.DefaultLabelId, Text = b.Label, X = m.X, Y = m.Y, Width = Math.Max(1, m.W), Height = Math.Max(1, m.H) });
                }

                _session.Ocrs.SaveView(project.RootPath, doc, image.Id, viewId, viewW, viewH, boxes, new byte[viewW * viewH]);
                return boxes.Count;
            }

            case "location":
            case "assembly-check":
            {
                bool assembly = target.TypeId == "assembly-check";
                var points = new List<LocationPoint>();
                var src = label.Points.Count > 0
                    ? label.Points
                    : AllBoxes(label, imgW, imgH).Select(b => (b.Label, b.X + b.W / 2, b.Y + b.H / 2)).ToList();
                if (assembly)
                {
                    var doc = _session.Assemblies.LoadOrCreate(project, target.Id);
                    foreach (var p in src)
                    {
                        var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, p.Label, StringComparison.OrdinalIgnoreCase));
                        var m = MapPointToView(view, p.Item2, p.Item3);
                        points.Add(new LocationPoint { ClassId = cls?.Id ?? doc.Palette.DefaultLabelId, X = m.X, Y = m.Y });
                    }

                    if (!doc.Images.TryGetValue(image.Id, out var rec))
                        doc.Images[image.Id] = rec = new LocationImageRecord { ImageId = image.Id };
                    rec.Views[viewId] = new LocationViewRecord { ViewId = viewId, Width = viewW, Height = viewH, Points = points };
                    _session.Assemblies.Save(project.RootPath, doc);
                }
                else
                {
                    var doc = _session.Locations.LoadOrCreate(project, target.Id);
                    foreach (var p in src)
                    {
                        var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, p.Label, StringComparison.OrdinalIgnoreCase));
                        var m = MapPointToView(view, p.Item2, p.Item3);
                        points.Add(new LocationPoint { ClassId = cls?.Id ?? doc.Palette.DefaultLabelId, X = m.X, Y = m.Y });
                    }

                    _session.Locations.SaveView(project.RootPath, doc, image.Id, viewId, viewW, viewH, points, new byte[viewW * viewH]);
                }

                return points.Count;
            }

            case "classify":
            {
                string? name = label.ImageClass ?? label.Polygons.FirstOrDefault()?.Label ?? label.Boxes.FirstOrDefault().Label;
                if (string.IsNullOrWhiteSpace(name))
                    return -1;
                var doc = _session.Classifications.LoadOrCreate(project, target.Id);
                var cls = doc.Palette.Classes.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                          ?? Classification.ClassificationPaletteService.Add(doc.Palette, name);
                _session.Classifications.AssignLabel(project.RootPath, doc, image.Id, viewId, cls.Id);
                return 1;
            }

            case "unsuper-segment":
            case "unsuper-classify":
            {
                string? name = label.ImageClass;
                bool hasDefect = label.Polygons.Count > 0 || label.Boxes.Count > 0 || (label.Mask?.Any(v => v != 0) ?? false);
                bool ok = name is not null ? IsOkName(name) : !hasDefect;
                if (target.TypeId == "unsuper-segment")
                {
                    var doc = _session.UnsuperSegs.LoadOrCreate(project, target.Id);
                    doc.Images[image.Id] = new Anomaly.UnsupervisedImageRecord { ImageId = image.Id, Status = ok ? Anomaly.UnsupervisedImageStatus.Ok : Anomaly.UnsupervisedImageStatus.Ng };
                    _session.UnsuperSegs.Save(project.RootPath, doc);
                }
                else
                {
                    var doc = _session.UnsuperClses.LoadOrCreate(project, target.Id);
                    doc.Images[image.Id] = new Anomaly.UnsupervisedImageRecord { ImageId = image.Id, Status = ok ? Anomaly.UnsupervisedImageStatus.Ok : Anomaly.UnsupervisedImageStatus.Ng };
                    _session.UnsuperClses.Save(project.RootPath, doc);
                }

                return 1;
            }

            default:
                _ = segCoords;
                return -1;
        }
    }

    private static bool IsOkName(string name) =>
        string.Equals(name, "OK", StringComparison.OrdinalIgnoreCase) || name is "良品" or "正常";

    private static byte ResolveSegClass(LabelPalette palette, string? name, ushort maskValue)
    {
        if (name is not null)
        {
            var cls = palette.Classes.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (cls is not null)
                return cls.Id;
            if (palette.Classes.Count == 1 && (string.Equals(name, "object", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(name)))
                return palette.Classes[0].Id;
            return LabelPaletteService.Add(palette, string.IsNullOrWhiteSpace(name) ? "缺陷" : name).Id;
        }

        var byId = palette.Classes.FirstOrDefault(c => c.Id == maskValue);
        if (byId is not null)
            return byId.Id;
        if (palette.Classes.Count == 1)
            return palette.Classes[0].Id;
        return LabelPaletteService.Add(palette, $"類別{maskValue}").Id;
    }

    private static IEnumerable<(string Label, double X, double Y, double W, double H)> AllBoxes(ParsedLabel label, int imgW, int imgH)
    {
        if (label.Mask is not null)
        {
            // 遮罩轉框：各類別的每個連通元件取外接矩形。
            var canvas = new MaskCanvas(label.MaskWidth, label.MaskHeight);
            for (int i = 0; i < canvas.Defect.Length && i < label.Mask.Length; i++)
                canvas.Defect[i] = (ushort)Math.Min(label.Mask[i], (ushort)254);
            foreach (var b in AnnotationConversionService.SegmentationToDetection(canvas, LabelPaletteService.CreateDefault()))
                yield return ($"類別{b.ClassId}", b.X, b.Y, b.Width, b.Height);
            yield break;
        }

        foreach (var b in label.Boxes)
            yield return (b.Label, b.X, b.Y, Math.Max(0, b.W), Math.Max(0, b.H));
        _ = imgW;
        _ = imgH;
    }

    private static (double X, double Y) MapPointToView(ViewItem? view, double x, double y)
    {
        if (view is null)
            return (x, y);
        var local = ViewGeometry.ToLocal(x, y, view.Cx, view.Cy, view.AngleDeg);
        var (outW, outH) = ViewImageCropper.GetOutputSize(view);
        return (local.X + outW * 0.5, local.Y + outH * 0.5);
    }

    private static (double X, double Y, double W, double H) MapBoxToView(ViewItem? view, double x, double y, double w, double h)
    {
        if (view is null)
            return (x, y, w, h);
        var corners = new[]
        {
            MapPointToView(view, x, y),
            MapPointToView(view, x + w, y),
            MapPointToView(view, x + w, y + h),
            MapPointToView(view, x, y + h)
        };
        double minX = corners.Min(p => p.X), minY = corners.Min(p => p.Y);
        return (minX, minY, corners.Max(p => p.X) - minX, corners.Max(p => p.Y) - minY);
    }

    private static void FillPolygon(MaskCanvas canvas, List<(double X, double Y)> points, byte classId)
    {
        if (points.Count < 3)
            return;
        int minY = Math.Clamp((int)Math.Floor(points.Min(p => p.Y)), 0, canvas.Height - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(points.Max(p => p.Y)), 0, canvas.Height - 1);
        for (int y = minY; y <= maxY; y++)
        {
            var xs = new List<double>();
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                var pi = points[i];
                var pj = points[j];
                if ((pi.Y > y) == (pj.Y > y))
                    continue;
                double x = (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) == 0 ? 1e-9 : (pj.Y - pi.Y)) + pi.X;
                xs.Add(x);
            }

            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int x0 = Math.Clamp((int)Math.Ceiling(xs[k]), 0, canvas.Width);
                int x1 = Math.Clamp((int)Math.Floor(xs[k + 1]), 0, canvas.Width - 1);
                for (int x = x0; x <= x1; x++)
                    canvas.Defect[canvas.Index(x, y)] = classId;
            }
        }
    }

    private static List<(double X, double Y)> CirclePoints(double cx, double cy, double r)
    {
        var pts = new List<(double X, double Y)>();
        for (int i = 0; i < 32; i++)
        {
            double a = i * Math.PI * 2 / 32;
            pts.Add((cx + r * Math.Cos(a), cy + r * Math.Sin(a)));
        }

        return pts;
    }

    private static void AddBoundsBox(ParsedLabel label, string name, List<(double X, double Y)> pts)
    {
        double minX = pts.Min(p => p.X), minY = pts.Min(p => p.Y);
        label.Boxes.Add((name, minX, minY, pts.Max(p => p.X) - minX, pts.Max(p => p.Y) - minY));
    }

    private static List<(double X, double Y)> ReadPoints(JsonElement shape, string key)
    {
        if (!shape.TryGetProperty(key, out var arr))
            return [];
        return ReadPointArray(arr);
    }

    private static List<(double X, double Y)> ReadPointArray(JsonElement arr)
    {
        var points = new List<(double X, double Y)>();
        if (arr.ValueKind != JsonValueKind.Array)
            return points;
        foreach (var pt in arr.EnumerateArray())
        {
            if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                points.Add((pt[0].GetDouble(), pt[1].GetDouble()));
            else if (pt.ValueKind == JsonValueKind.Object)
                points.Add((GetDouble(pt, "x"), GetDouble(pt, "y")));
        }

        return points;
    }

    private static int GetInt(JsonElement e, params string[] names) => (int)Math.Round(GetDouble(e, names));

    private static double GetDouble(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return 0;
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        return 0;
    }

    private static int ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double ParseDouble(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
