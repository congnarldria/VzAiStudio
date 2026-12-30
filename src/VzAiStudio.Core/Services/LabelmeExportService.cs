using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.ExternalLabeling;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Services;

/// <summary>Labelme 匯出結果摘要。</summary>
public sealed class LabelmeExportResult
{
    public int FileCount { get; set; }
    public int ShapeCount { get; set; }
    public List<string> Files { get; } = new();
    public List<string> Messages { get; } = new();

    public string Summary => $"已匯出 {FileCount} 個 Labelme JSON，共 {ShapeCount} 個標注形狀。" +
        (Messages.Count == 0 ? "" : "\n" + string.Join("\n", Messages));
}

/// <summary>
/// 將分割模組（由遮罩追蹤外輪廓成 polygon）與檢測模組（rectangle 兩點框）的標注匯出為標準 Labelme JSON。
/// 輸出可被 <see cref="ThirdPartyAnnotationImportService.ImportLabelme"/> 正確讀回。
/// </summary>
public static class LabelmeExportService
{
    public const string LabelmeVersion = "5.5.0";

    public sealed class LabelmeShape
    {
        public string Label { get; set; } = "";
        public string ShapeType { get; set; } = "polygon";
        public List<(double X, double Y)> Points { get; set; } = new();
        public int? GroupId { get; set; }
        public string Description { get; set; } = "";
        public bool Difficult { get; set; }
        public Dictionary<string, bool> Flags { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Attributes { get; set; } = new(StringComparer.Ordinal);
        public double? Score { get; set; }
        public double? Direction { get; set; }
        public bool IsHole { get; set; }
    }

    /// <summary>匯出指定模組全部影像的 Labelme JSON 到資料夾（每張影像一個 JSON）。</summary>
    public static LabelmeExportResult ExportModule(StudioSession session, OpenProjectState project, Flow.FlowNodeRecord node, string outputDir)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        if (node.TypeId is not ("segment" or "detection"))
            throw new StudioException("Labelme 標注匯出目前支援分割與檢測模組。");
        Directory.CreateDirectory(outputDir);

        var result = new LabelmeExportResult();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in project.Catalog.Images)
        {
            int width = image.Width, height = image.Height;
            if (width <= 0 || height <= 0)
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (File.Exists(path))
                    Imaging.ImageDimensionReader.TryRead(path, out width, out height);
            }

            List<LabelmeShape> shapes;
            try
            {
                if (node.TypeId == "segment")
                {
                    var doc = session.Segmentations.LoadOrCreate(project, node.Id);
                    if (width <= 0 || height <= 0)
                    {
                        result.Messages.Add($"{image.FileName}：無法取得影像尺寸，已略過。");
                        continue;
                    }

                    var merged = session.Segmentations.LoadMergedCanvas(project.RootPath, doc, image.Id, width, height);
                    foreach (var u in merged.Unreadable)
                        result.Messages.Add($"{image.FileName}：{u}");
                    shapes = MaskToPolygons(merged.Canvas, doc.Palette);
                }
                else
                {
                    shapes = DetectionShapes(session, project, node.Id, image.Id, ref width, ref height);
                }
            }
            catch (Exception ex)
            {
                result.Messages.Add($"{image.FileName}：讀取標注失敗，已略過。{ex.Message}");
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(image.FileName);
            string name = stem + ".json";
            int n = 2;
            while (!used.Add(name))
                name = $"{stem}_{n++}.json";
            var outPath = Path.Combine(outputDir, name);
            File.WriteAllText(outPath, BuildJson(image.FileName, width, height, shapes), new System.Text.UTF8Encoding(false));
            result.Files.Add(outPath);
            result.FileCount++;
            result.ShapeCount += shapes.Count;
        }

        return result;
    }

    private static List<LabelmeShape> DetectionShapes(StudioSession session, OpenProjectState project, string nodeId, string imageId, ref int width, ref int height)
    {
        var doc = session.Detections.LoadOrCreate(project, nodeId);
        var shapes = new List<LabelmeShape>();
        var viewIds = new List<string> { ViewClipBuilder.FullViewId };
        var dir = Path.Combine(DetectionService.NodeDir(project.RootPath, nodeId), "boxes", imageId);
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "*" + Format.StudioFormat.DetectionBoxSuffix))
            {
                var id = Path.GetFileName(file);
                id = id[..^Format.StudioFormat.DetectionBoxSuffix.Length];
                if (id.Length > 0 && !viewIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                    viewIds.Add(id);
            }
        }

        foreach (var viewId in viewIds)
        {
            var boxPath = DetectionService.BoxPath(project.RootPath, nodeId, imageId, viewId);
            if (!File.Exists(boxPath))
                continue;
            var file = IO.JsonFileStore.Read<DetectionBoxFile>(boxPath, "檢測框檔");
            if (string.Equals(viewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase) && file.Width > 0 && file.Height > 0 && (width <= 0 || height <= 0))
            {
                width = file.Width;
                height = file.Height;
            }

            ViewItem? view = null;
            if (!string.Equals(viewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase))
            {
                view = FindView(session, project, nodeId, imageId, viewId);
                if (view is null)
                    continue; // 找不到視圖幾何時無法映回原圖，誠實略過該視圖。
            }

            foreach (var b in file.Boxes ?? [])
            {
                double x = b.X, y = b.Y, w = b.Width, h = b.Height;
                if (view is not null)
                {
                    // 旋轉視圖以四角映回原圖後取外接矩形。
                    var corners = new[]
                    {
                        ViewImageCropper.MapPointToOriginal(view, x, y),
                        ViewImageCropper.MapPointToOriginal(view, x + w, y),
                        ViewImageCropper.MapPointToOriginal(view, x + w, y + h),
                        ViewImageCropper.MapPointToOriginal(view, x, y + h)
                    };
                    double minX = corners.Min(p => p.X), minY = corners.Min(p => p.Y);
                    x = minX;
                    y = minY;
                    w = corners.Max(p => p.X) - minX;
                    h = corners.Max(p => p.Y) - minY;
                }

                var cls = doc.Palette.Classes.FirstOrDefault(c => c.Id == b.ClassId);
                shapes.Add(new LabelmeShape
                {
                    Label = cls?.Name ?? $"類別{b.ClassId}",
                    ShapeType = "rectangle",
                    Points = [(x, y), (x + w, y + h)]
                });
            }
        }

        return shapes;
    }

    private static ViewItem? FindView(StudioSession session, OpenProjectState project, string nodeId, string imageId, string viewId)
    {
        var vcId = UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, nodeId);
        if (vcId is null)
            return null;
        var doc = session.ViewConverters.PeekOrDefault(project.RootPath, vcId);
        var snap = doc.LastApplied.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        var view = snap?.Views.FirstOrDefault(v => string.Equals(v.ViewId, viewId, StringComparison.OrdinalIgnoreCase));
        if (view is null && doc.Images.TryGetValue(imageId, out var st))
            view = st.Views.FirstOrDefault(v => string.Equals(v.ViewId, viewId, StringComparison.OrdinalIgnoreCase));
        return view;
    }

    /// <summary>把缺陷遮罩依類別拆成連通元件，並追蹤每個元件的外輪廓成多邊形。</summary>
    public static List<LabelmeShape> MaskToPolygons(MaskCanvas canvas, LabelPalette palette)
    {
        var shapes = new List<LabelmeShape>();
        int w = canvas.Width, h = canvas.Height;
        var classIds = canvas.Defect.Where(v => v != 0).Distinct().OrderBy(v => v).ToList();
        int groupId = 1;
        foreach (var classId in classIds)
        {
            var name = palette.Classes.FirstOrDefault(c => c.Id == classId)?.Name ?? $"類別{classId}";
            var visited = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int idx = y * w + x;
                    if (visited[idx] || canvas.Defect[idx] != classId)
                        continue;
                    // 以 8 連通收集元件。
                    var component = new List<int>();
                    var stack = new Stack<int>();
                    stack.Push(idx);
                    visited[idx] = true;
                    while (stack.Count > 0)
                    {
                        int cur = stack.Pop();
                        component.Add(cur);
                        int cx = cur % w, cy = cur / w;
                        for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = cx + dx, ny = cy + dy;
                            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                            int ni = ny * w + nx;
                            if (visited[ni] || canvas.Defect[ni] != classId) continue;
                            visited[ni] = true;
                            stack.Push(ni);
                        }
                    }

                    var polygon = TraceAndSimplify(component, canvas.Defect, classId, w, h);
                    if (polygon.Count == 0)
                        continue;

                    int gid = groupId++;
                    shapes.Add(new LabelmeShape
                    {
                        Label = name,
                        ShapeType = "polygon",
                        GroupId = gid,
                        Points = AdjustForImporterFill(polygon, canvas.Defect, classId, w, h)
                    });

                    foreach (var hole in FindHoleComponents(component, canvas.Defect, classId, w, h))
                    {
                        var holeMask = new ushort[w * h];
                        foreach (int hi in hole)
                            holeMask[hi] = 1;
                        var holePoly = TraceAndSimplify(hole, holeMask, 1, w, h);
                        if (holePoly.Count == 0)
                            continue;
                        var holeShape = new LabelmeShape
                        {
                            Label = name,
                            ShapeType = "polygon",
                            GroupId = gid,
                            Description = LabelmeJsonCodec.HoleDescription,
                            IsHole = true,
                            Points = AdjustForImporterFill(holePoly, holeMask, 1, w, h)
                        };
                        holeShape.Flags[LabelmeJsonCodec.HoleFlagName] = true;
                        shapes.Add(holeShape);
                    }
                }
            }
        }

        return shapes;
    }

    private static List<(int X, int Y)> TraceAndSimplify(List<int> component, ushort[] defect, ushort classId, int w, int h)
    {
        var polygon = TraceOuterContour(component, defect, classId, w, h);
        polygon = SimplifyCollinear(polygon);
        if (polygon.Count == 0)
            return polygon;
        if (polygon.Count < 3)
        {
            // 單點或兩點元件：以像素外框矩形輸出，確保匯入時能還原。
            int minX = component.Min(i => i % w), maxX = component.Max(i => i % w);
            int minY = component.Min(i => i / w), maxY = component.Max(i => i / w);
            polygon = [(minX, minY), (maxX + 1, minY), (maxX + 1, maxY + 1), (minX, maxY + 1)];
        }

        return polygon;
    }

    /// <summary>
    /// 找出被元件包圍的孔洞。元件採 8 連通，孔洞採 4 連通，避免對角相接被誤判成孔。
    /// </summary>
    private static List<List<int>> FindHoleComponents(List<int> component, ushort[] defect, ushort classId, int w, int h)
    {
        var inComponent = new bool[w * h];
        foreach (int i in component)
            inComponent[i] = true;

        int minX = component.Min(i => i % w), maxX = component.Max(i => i % w);
        int minY = component.Min(i => i / w), maxY = component.Max(i => i / w);
        var outside = new bool[w * h];
        var queue = new Queue<int>();

        void TryEnqueue(int x, int y)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h)
                return;
            int i = y * w + x;
            if (outside[i] || inComponent[i])
                return;
            outside[i] = true;
            queue.Enqueue(i);
        }

        for (int x = minX; x <= maxX; x++)
        {
            TryEnqueue(x, minY);
            TryEnqueue(x, maxY);
        }

        for (int y = minY; y <= maxY; y++)
        {
            TryEnqueue(minX, y);
            TryEnqueue(maxX, y);
        }

        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            int cx = cur % w, cy = cur / w;
            TryEnqueue(cx + 1, cy);
            TryEnqueue(cx - 1, cy);
            TryEnqueue(cx, cy + 1);
            TryEnqueue(cx, cy - 1);
        }

        var holes = new List<List<int>>();
        var seen = new bool[w * h];
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                int idx = y * w + x;
                if (seen[idx] || inComponent[idx] || outside[idx])
                    continue;
                var hole = new List<int>();
                var stack = new Stack<int>();
                stack.Push(idx);
                seen[idx] = true;
                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    hole.Add(cur);
                    int cx = cur % w, cy = cur / w;
                    foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
                    {
                        if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                            continue;
                        int ni = ny * w + nx;
                        if (seen[ni] || inComponent[ni] || outside[ni])
                            continue;
                        seen[ni] = true;
                        stack.Push(ni);
                    }
                }

                if (hole.Count > 0)
                    holes.Add(hole);
            }
        }

        _ = defect;
        _ = classId;
        return holes;
    }

    /// <summary>
    /// 以像素邊界（crack following）追蹤元件外輪廓，輸出位於像素格線上的頂點。
    /// 方向：0=右、1=下、2=左、3=上。沿著邊界前進時保持元件在右手邊。
    /// </summary>
    private static List<(int X, int Y)> TraceOuterContour(List<int> component, ushort[] defect, ushort classId, int w, int h)
    {
        bool Inside(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && defect[y * w + x] == classId;

        // 起點：元件中最上方、最左方的像素，其左上角。
        int start = component.OrderBy(i => i / w).ThenBy(i => i % w).First();
        int sx = start % w, sy = start / w;
        var points = new List<(int X, int Y)>();
        int px = sx, py = sy;
        int dir = 0; // 起點像素上方必為外部，沿上緣向右走，元件在右手邊（下方）。
        int guard = 0, maxSteps = component.Count * 8 + 16;
        do
        {
            points.Add((px, py));
            // 依目前方向決定前方左右兩側的像素，選擇轉彎。
            // 右側優先（保持貼著元件），其次直行，再其次左轉。
            int[] order = [1, 0, -1]; // 相對轉向：右轉、直行、左轉
            bool moved = false;
            foreach (int turn in order)
            {
                int nd = (dir + turn + 4) % 4;
                // 判斷沿 nd 方向前進時，右手邊是否為元件像素，且前方不會走出邊界線段以外。
                if (RightPixelInside(px, py, nd, Inside) && EdgeSeparates(px, py, nd, Inside))
                {
                    (px, py) = nd switch
                    {
                        0 => (px + 1, py),
                        1 => (px, py + 1),
                        2 => (px - 1, py),
                        _ => (px, py - 1)
                    };
                    dir = nd;
                    moved = true;
                    break;
                }
            }

            if (!moved)
                break;
            guard++;
        }
        while ((px != sx || py != sy) && guard < maxSteps);

        return points;
    }

    /// <summary>從格點 (px,py) 沿方向 nd 前進的單位邊，其右手邊像素是否屬於元件。</summary>
    private static bool RightPixelInside(int px, int py, int nd, Func<int, int, bool> inside) => nd switch
    {
        0 => inside(px, py),         // 向右：右手邊是下方像素 (px, py)
        1 => inside(px - 1, py),     // 向下：右手邊是左方像素
        2 => inside(px - 1, py - 1), // 向左：右手邊是上方像素
        _ => inside(px, py - 1)      // 向上：右手邊是右方像素
    };

    /// <summary>該單位邊是否分隔元件內外（避免走進元件內部的邊）。</summary>
    private static bool EdgeSeparates(int px, int py, int nd, Func<int, int, bool> inside)
    {
        return nd switch
        {
            0 => inside(px, py) != inside(px, py - 1),
            1 => inside(px - 1, py) != inside(px, py),
            2 => inside(px - 1, py - 1) != inside(px - 1, py),
            _ => inside(px, py - 1) != inside(px - 1, py - 1)
        };
    }

    /// <summary>
    /// 既有 Labelme 匯入的多邊形填充採「左緣 ceil、右緣 floor（含）」與掃描線通過像素列的規則，
    /// 直接使用像素格線座標時，右緣與下緣會多填一排像素。
    /// 因此把屬於元件右緣的頂點 X、屬於元件下緣的頂點 Y 往內縮 0.001，讓讀回的遮罩與原遮罩逐像素一致。
    /// </summary>
    private static List<(double X, double Y)> AdjustForImporterFill(List<(int X, int Y)> polygon, ushort[] defect, ushort classId, int w, int h)
    {
        bool Inside(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && defect[y * w + x] == classId;
        const double eps = 0.001;
        var result = new List<(double X, double Y)>(polygon.Count);
        foreach (var (vx, vy) in polygon)
        {
            bool left = Inside(vx - 1, vy - 1) || Inside(vx - 1, vy);
            bool right = Inside(vx, vy - 1) || Inside(vx, vy);
            bool above = Inside(vx - 1, vy - 1) || Inside(vx, vy - 1);
            bool below = Inside(vx - 1, vy) || Inside(vx, vy);
            double x = left && !right ? vx - eps : vx;
            double y = above && !below ? vy - eps : vy;
            result.Add((x, y));
        }

        return result;
    }
    private static List<(int X, int Y)> SimplifyCollinear(List<(int X, int Y)> pts)
    {
        if (pts.Count < 3)
            return pts;
        var result = new List<(int X, int Y)>();
        for (int i = 0; i < pts.Count; i++)
        {
            var prev = pts[(i - 1 + pts.Count) % pts.Count];
            var cur = pts[i];
            var next = pts[(i + 1) % pts.Count];
            long cross = (long)(cur.X - prev.X) * (next.Y - cur.Y) - (long)(cur.Y - prev.Y) * (next.X - cur.X);
            if (cross != 0)
                result.Add(cur);
        }

        return result;
    }

    /// <summary>產生標準 Labelme／X-AnyLabeling 相容 JSON 文字。</summary>
    public static string BuildJson(string imageFileName, int width, int height, IReadOnlyList<LabelmeShape> shapes)
    {
        var document = new LabelmeDocument
        {
            Version = LabelmeVersion,
            ImagePath = imageFileName,
            ImageHeight = height,
            ImageWidth = width
        };
        foreach (var s in shapes)
        {
            var record = new LabelmeShapeRecord
            {
                Label = s.IsHole ? s.Label + LabelmeJsonCodec.HoleLabelSuffix : s.Label,
                ShapeType = s.ShapeType,
                Points = [.. s.Points],
                GroupId = s.GroupId,
                Description = s.IsHole ? LabelmeJsonCodec.HoleDescription : s.Description,
                Difficult = s.Difficult,
                Score = s.Score,
                Direction = s.Direction,
                Flags = new Dictionary<string, bool>(s.Flags, StringComparer.Ordinal)
            };
            if (s.IsHole)
                record.Flags[LabelmeJsonCodec.HoleFlagName] = true;
            foreach (var attr in s.Attributes)
                record.Attributes[attr.Key] = JsonSerializer.SerializeToElement(attr.Value);
            document.Shapes.Add(record);
        }

        return LabelmeJsonCodec.Write(document);
    }
}
