using VzAiStudio.Core.Flow;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Location;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 上游幾何匹配（geometry-match）或定位（location）偵測出的標準化目標姿態，
/// 供視圖轉換器自動建立轉正對齊 ROI。
/// </summary>
public sealed class AlignedTargetPose
{
    public int TargetIndex { get; init; }
    public string SourceNodeId { get; init; } = "";
    public string SourceTypeId { get; init; } = "";
    public double Cx { get; init; }
    public double Cy { get; init; }
    /// <summary>目標在原圖中的旋轉角度（度，與 GeometricMatchEngine / ViewImageCropper 座標定義一致）。</summary>
    public double AngleDeg { get; init; }
    public double Scale { get; init; } = 1.0;
    public double TemplateWidth { get; init; }
    public double TemplateHeight { get; init; }
    public double Score { get; init; } = 1.0;
    public int ClassId { get; init; } = 1;
    public string Label { get; init; } = "";
}

/// <summary>
/// 視圖（轉正標準座標系）與原圖（旋轉／偏移座標系）之間的雙向 2D 仿射變換矩陣。
/// 前向定義與 ViewImageCropper 完全一致：
///   原圖像素中心 (ox + 0.5, oy + 0.5) = M * (vx + 0.5, vy + 0.5)
/// 因此以像素索引 (vx, vy) ↔ (ox, oy) 表示時：
///   ox = M11 * vx + M12 * vy + Tx
///   oy = M21 * vx + M22 * vy + Ty
/// 逆矩陣 Inv 將原圖像素索引 (ox, oy) 精準映射回轉正視圖像素索引 (vx, vy)。
/// </summary>
public readonly struct ViewAffineTransform2D
{
    public double M11 { get; }
    public double M12 { get; }
    public double Tx { get; }
    public double M21 { get; }
    public double M22 { get; }
    public double Ty { get; }

    public double Inv11 { get; }
    public double Inv12 { get; }
    public double InvTx { get; }
    public double Inv21 { get; }
    public double Inv22 { get; }
    public double InvTy { get; }

    public int ViewWidth { get; }
    public int ViewHeight { get; }

    public ViewAffineTransform2D(
        double m11, double m12, double tx,
        double m21, double m22, double ty,
        int viewWidth, int viewHeight)
    {
        M11 = m11;
        M12 = m12;
        Tx = tx;
        M21 = m21;
        M22 = m22;
        Ty = ty;
        ViewWidth = viewWidth;
        ViewHeight = viewHeight;

        double det = m11 * m22 - m12 * m21;
        if (Math.Abs(det) < 1e-12)
        {
            Inv11 = 1; Inv12 = 0; InvTx = 0;
            Inv21 = 0; Inv22 = 1; InvTy = 0;
        }
        else
        {
            double invDet = 1.0 / det;
            Inv11 = m22 * invDet;
            Inv12 = -m12 * invDet;
            Inv21 = -m21 * invDet;
            Inv22 = m11 * invDet;
            InvTx = -(Inv11 * tx + Inv12 * ty);
            InvTy = -(Inv21 * tx + Inv22 * ty);
        }
    }

    /// <summary>由 ViewItem 建立雙向 2D 仿射變換矩陣（支援任意旋轉角）。</summary>
    public static ViewAffineTransform2D FromView(ViewItem view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var (outW, outH) = ViewImageCropper.GetOutputSize(view);
        double rad = ViewGeometry.DegToRad(view.AngleDeg);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double halfW = outW * 0.5;
        double halfH = outH * 0.5;

        double shiftX = 0.5 - halfW;
        double shiftY = 0.5 - halfH;
        double tx = view.Cx + shiftX * cos - shiftY * sin - 0.5;
        double ty = view.Cy + shiftX * sin + shiftY * cos - 0.5;

        return new ViewAffineTransform2D(
            cos, -sin, tx,
            sin, cos, ty,
            outW, outH);
    }

    /// <summary>視圖像素座標 (vx, vy) 轉回原圖像素座標 (ox, oy)。</summary>
    public ViewPoint ViewToOriginal(double vx, double vy) =>
        new(M11 * vx + M12 * vy + Tx, M21 * vx + M22 * vy + Ty);

    /// <summary>原圖像素座標 (ox, oy) 轉至視圖像素座標 (vx, vy)。</summary>
    public ViewPoint OriginalToView(double ox, double oy) =>
        new(Inv11 * ox + Inv12 * oy + InvTx, Inv21 * ox + Inv22 * oy + InvTy);

    /// <summary>把視圖座標系的多邊形輪廓反投影回原圖座標系。</summary>
    public List<ViewPoint> MapPolygonToOriginal(IReadOnlyList<ViewPoint> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        var result = new List<ViewPoint>(polygon.Count);
        for (int i = 0; i < polygon.Count; i++)
            result.Add(ViewToOriginal(polygon[i].X, polygon[i].Y));
        return result;
    }

    /// <summary>把視圖座標系的軸對齊外框反投影為原圖座標系的外接矩形。</summary>
    public (double X, double Y, double Width, double Height) MapBoxToOriginal(double x, double y, double width, double height)
    {
        var corners = new[]
        {
            ViewToOriginal(x, y),
            ViewToOriginal(x + width, y),
            ViewToOriginal(x + width, y + height),
            ViewToOriginal(x, y + height)
        };
        var bounds = ViewGeometry.BoundsOf(corners);
        return (bounds.MinX, bounds.MinY, Math.Max(0, bounds.Width), Math.Max(0, bounds.Height));
    }

    /// <summary>把視圖座標系的單通道類別遮罩反投影回原圖座標系。</summary>
    public byte[] MapMaskToOriginal(byte[] viewMask, int origWidth, int origHeight)
    {
        ArgumentNullException.ThrowIfNull(viewMask);
        var dst = new byte[Math.Max(0, origWidth * origHeight)];
        if (ViewWidth <= 0 || ViewHeight <= 0 || viewMask.Length < ViewWidth * ViewHeight)
            return dst;

        for (int oy = 0; oy < origHeight; oy++)
        {
            double baseVx = Inv12 * oy + InvTx;
            double baseVy = Inv22 * oy + InvTy;
            int dstRow = oy * origWidth;
            for (int ox = 0; ox < origWidth; ox++)
            {
                int sx = (int)Math.Round(baseVx + Inv11 * ox);
                int sy = (int)Math.Round(baseVy + Inv21 * ox);
                if ((uint)sx < (uint)ViewWidth && (uint)sy < (uint)ViewHeight)
                    dst[dstRow + ox] = viewMask[sy * ViewWidth + sx];
            }
        }

        return dst;
    }
}

/// <summary>
/// 幾何匹配（Shape Match）／定位（Location）串聯視圖轉換器自動轉正對齊引擎。
/// 負責沿流程尋找上游匹配來源、萃取目標姿態、計算補償旋轉與偏移後的轉正 ROI 視圖。
/// </summary>
public static class LocationAlignmentEngine
{
    public const string GeometricMatchTypeId = "geometry-match";
    public const string LocationTypeId = "location";

    /// <summary>把角度正規化至 (-180, 180] 度。</summary>
    public static double NormalizeAngleDeg(double angleDeg)
    {
        double a = angleDeg % 360.0;
        if (a <= -180.0) a += 360.0;
        if (a > 180.0) a -= 360.0;
        return Math.Abs(a) < 1e-9 ? 0.0 : a;
    }

    /// <summary>
    /// 沿流程入邊（BFS）尋找視圖轉換節點最近的上游「幾何匹配」或「定位」節點。
    /// 若中間經過前處理節點仍可正確追溯；若無對應上游節點則回傳 null。
    /// </summary>
    public static FlowNodeRecord? FindUpstreamAlignmentSource(FlowDocument flow, string viewConverterNodeId)
    {
        ArgumentNullException.ThrowIfNull(flow);
        if (string.IsNullOrWhiteSpace(viewConverterNodeId))
            return null;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { viewConverterNodeId };
        var queue = new Queue<string>();
        foreach (var edge in FlowGraph.Incoming(flow, viewConverterNodeId))
        {
            if (visited.Add(edge.FromNodeId))
                queue.Enqueue(edge.FromNodeId);
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var node = FlowGraph.FindNode(flow, cur);
            if (node is not null && IsAlignmentSourceType(node.TypeId))
                return node;

            foreach (var edge in FlowGraph.Incoming(flow, cur))
            {
                if (visited.Add(edge.FromNodeId))
                    queue.Enqueue(edge.FromNodeId);
            }
        }

        return null;
    }

    /// <summary>判斷節點類型是否可作為視圖對齊的上游定位來源。</summary>
    public static bool IsAlignmentSourceType(string? typeId) =>
        string.Equals(typeId, GeometricMatchTypeId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(typeId, LocationTypeId, StringComparison.OrdinalIgnoreCase);

    /// <summary>將幾何匹配命中結果轉換為標準化對齊姿態列表。</summary>
    public static List<AlignedTargetPose> ExtractFromGeometricMatch(
        string nodeId,
        GeometricMatchDocument doc,
        IReadOnlyList<GeometricMatchHit>? hits)
    {
        var result = new List<AlignedTargetPose>();
        if (hits is null || hits.Count == 0)
            return result;

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var tmpl = doc.Templates.FirstOrDefault(t => t.ClassId == hit.ClassId) ?? doc.Templates.FirstOrDefault();
            double tw = tmpl is not null && tmpl.Width > 0 ? tmpl.Width : 0;
            double th = tmpl is not null && tmpl.Height > 0 ? tmpl.Height : 0;
            result.Add(new AlignedTargetPose
            {
                TargetIndex = i,
                SourceNodeId = nodeId,
                SourceTypeId = GeometricMatchTypeId,
                Cx = hit.X,
                Cy = hit.Y,
                AngleDeg = hit.AngleDeg,
                Scale = hit.Scale > 1e-6 ? hit.Scale : 1.0,
                TemplateWidth = tw,
                TemplateHeight = th,
                Score = hit.Score,
                ClassId = hit.ClassId,
                Label = tmpl?.Name ?? $"目標{hit.ClassId}"
            });
        }

        return result;
    }

    /// <summary>
    /// 將定位模組推論快取（節點模板 2D 姿態 Poses 或關鍵點 RawPoints）轉換為標準化對齊姿態列表。
    /// </summary>
    public static List<AlignedTargetPose> ExtractFromLocation(
        string nodeId,
        LocationPredictionCache? cache,
        double defaultWidth,
        double defaultHeight,
        bool preferPose = true)
    {
        var result = new List<AlignedTargetPose>();
        if (cache is null)
            return result;

        if (preferPose && cache.Poses is { Count: > 0 })
        {
            for (int i = 0; i < cache.Poses.Count; i++)
            {
                var pose = cache.Poses[i];
                double score = 1.0 / (1.0 + Math.Max(0.0, pose.Error));
                result.Add(new AlignedTargetPose
                {
                    TargetIndex = i,
                    SourceNodeId = nodeId,
                    SourceTypeId = LocationTypeId,
                    Cx = pose.X,
                    Cy = pose.Y,
                    AngleDeg = pose.AngleDeg,
                    Scale = pose.Scale > 1e-6 ? pose.Scale : 1.0,
                    TemplateWidth = defaultWidth,
                    TemplateHeight = defaultHeight,
                    Score = score,
                    ClassId = 1,
                    Label = string.IsNullOrWhiteSpace(pose.TemplateName) ? $"姿態{i + 1}" : pose.TemplateName
                });
            }

            return result;
        }

        if (cache.RawPoints is { Count: > 0 })
        {
            for (int i = 0; i < cache.RawPoints.Count; i++)
            {
                var pt = cache.RawPoints[i];
                result.Add(new AlignedTargetPose
                {
                    TargetIndex = i,
                    SourceNodeId = nodeId,
                    SourceTypeId = LocationTypeId,
                    Cx = pt.X,
                    Cy = pt.Y,
                    AngleDeg = pt.AngleDeg,
                    Scale = 1.0,
                    TemplateWidth = pt.Width > 1 ? pt.Width : defaultWidth,
                    TemplateHeight = pt.Height > 1 ? pt.Height : defaultHeight,
                    Score = pt.Score,
                    ClassId = pt.ClassId,
                    Label = $"定位點{i + 1}"
                });
            }
        }

        return result;
    }

    /// <summary>
    /// 依上游偵測到的目標姿態清單與對齊設定，產生可送入 ViewImageCropper 轉正裁切的 ViewItem 清單。
    /// 支援多目標與任意旋轉角；無目標時回傳空清單而不崩潰。
    /// </summary>
    public static List<ViewItem> BuildAlignedViews(
        IReadOnlyList<AlignedTargetPose>? poses,
        ViewLocationAlignSettings settings,
        string? viewIdPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var views = new List<ViewItem>();
        if (poses is null || poses.Count == 0)
            return views;

        var cfg = settings.Clone();
        cfg.Clamp();

        var filtered = poses
            .Where(p => p.Score >= cfg.MinScore)
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.TargetIndex)
            .ToList();

        if (cfg.MaxTargets > 0 && filtered.Count > cfg.MaxTargets)
            filtered = filtered.Take(cfg.MaxTargets).ToList();

        string prefix = string.IsNullOrWhiteSpace(viewIdPrefix) ? "align" : viewIdPrefix.Trim();
        string groupId = $"{prefix}_group";

        for (int i = 0; i < filtered.Count; i++)
        {
            var pose = filtered[i];
            double scale = cfg.CompensateScale && pose.Scale > 1e-6 ? pose.Scale : 1.0;

            double angleDeg = cfg.CompensateRotation
                ? NormalizeAngleDeg(pose.AngleDeg - cfg.ReferenceAngleDeg + cfg.ExtraAngleDeg)
                : NormalizeAngleDeg(cfg.ExtraAngleDeg);

            double width;
            double height;
            if (cfg.RoiMode == ViewAlignmentRoiMode.AutoFromMatch && pose.TemplateWidth > 1 && pose.TemplateHeight > 1)
            {
                width = Math.Max(ViewGeometry.MinViewSize, pose.TemplateWidth * cfg.SizeScale * scale);
                height = Math.Max(ViewGeometry.MinViewSize, pose.TemplateHeight * cfg.SizeScale * scale);
            }
            else
            {
                width = Math.Max(ViewGeometry.MinViewSize, cfg.RoiWidth);
                height = Math.Max(ViewGeometry.MinViewSize, cfg.RoiHeight);
            }

            // 相對偏移 (OffsetX, OffsetY) 定義於轉正後的標準視圖座標系，需依目標旋轉角轉回原圖座標系。
            double rad = ViewGeometry.DegToRad(angleDeg);
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double cx = pose.Cx + (cfg.OffsetX * cos - cfg.OffsetY * sin) * scale;
            double cy = pose.Cy + (cfg.OffsetX * sin + cfg.OffsetY * cos) * scale;

            views.Add(new ViewItem
            {
                ViewId = $"{prefix}_{i + 1}",
                TransformGroupId = groupId,
                Cx = cx,
                Cy = cy,
                Width = width,
                Height = height,
                AngleDeg = angleDeg,
                ErodeDilate = 0,
                Source = ViewSourceKind.LocationAligned
            });
        }

        return views;
    }
}
