using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 遮罩與反選。第 5 階段沒有真實上游推理時，自動遮罩必須誠實提示，不可假裝已有結果。
/// </summary>
public static class ViewMaskEngine
{
    public const string NoUpstreamMessage = "上游節點尚未推理，無可用結果區域";

    public static ViewOperationResult TryBuildAutoMasks(
        string imageId,
        IReadOnlyList<UpstreamResultRegion>? upstreamRegions,
        bool useFullImageAsTestSource,
        double imageWidth,
        double imageHeight,
        out List<ViewMaskRegion> masks)
    {
        masks = [];
        var matched = (upstreamRegions ?? [])
            .Where(r => string.Equals(r.ImageId, imageId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matched.Count > 0)
        {
            foreach (var region in matched)
            {
                if (region.Points is null || region.Points.Count < 3)
                    continue;
                masks.Add(new ViewMaskRegion
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Shape = region.Points.Count == 4 ? ViewMaskShape.Rectangle : ViewMaskShape.Polygon,
                    Mode = ViewMaskMode.Include,
                    Source = ViewMaskSource.Auto,
                    Points = region.Points.ToList(),
                    Label = region.ClassName ?? region.ClassId
                });
            }

            if (masks.Count == 0)
                return ViewOperationResult.Fail(NoUpstreamMessage);
            return ViewOperationResult.Ok($"已依上游結果產生 {masks.Count} 個自動遮罩。");
        }

        if (useFullImageAsTestSource)
        {
            ViewUnitConverter.EnsureImageSize(imageWidth, imageHeight);
            masks.Add(new ViewMaskRegion
            {
                Id = Guid.NewGuid().ToString("N"),
                Shape = ViewMaskShape.Rectangle,
                Mode = ViewMaskMode.Include,
                Source = ViewMaskSource.Auto,
                Label = "整張圖測試來源",
                Points =
                [
                    new ViewPoint(0, 0),
                    new ViewPoint(imageWidth, 0),
                    new ViewPoint(imageWidth, imageHeight),
                    new ViewPoint(0, imageHeight)
                ]
            });
            return ViewOperationResult.Ok("目前沒有上游推理結果，已改用整張圖作為測試來源產生遮罩。");
        }

        return ViewOperationResult.Fail(NoUpstreamMessage);
    }

    public static bool Contains(ViewMaskRegion mask, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(mask);
        if (mask.Points is null || mask.Points.Count == 0)
            return false;

        if (mask.Shape == ViewMaskShape.Rectangle && mask.Points.Count >= 2)
        {
            var box = ViewGeometry.BoundsOf(mask.Points);
            return x >= box.MinX - ViewGeometry.Epsilon && x <= box.MaxX + ViewGeometry.Epsilon &&
                   y >= box.MinY - ViewGeometry.Epsilon && y <= box.MaxY + ViewGeometry.Epsilon;
        }

        return ViewGeometry.PointInPolygon(mask.Points, x, y);
    }

    /// <summary>
    /// 判斷點是否落在有效區域。反選時把遮罩區域之外當成有效範圍。
    /// 沒有遮罩時整張圖都有效。
    /// </summary>
    public static bool IsEffectivePoint(
        double x,
        double y,
        IReadOnlyList<ViewMaskRegion> masks,
        bool invertMask)
    {
        if (masks is null || masks.Count == 0)
            return !invertMask || true;

        bool inInclude = false;
        bool hasInclude = false;
        bool inExclude = false;
        foreach (var mask in masks)
        {
            bool hit = Contains(mask, x, y);
            if (mask.Mode == ViewMaskMode.Include)
            {
                hasInclude = true;
                if (hit)
                    inInclude = true;
            }
            else if (hit)
            {
                inExclude = true;
            }
        }

        bool effective = hasInclude ? inInclude && !inExclude : !inExclude;
        return invertMask ? !effective : effective;
    }

    public static bool IsTileFullyMasked(
        AutoSplitTile tile,
        double imageWidth,
        double imageHeight,
        IReadOnlyList<ViewMaskRegion> masks,
        bool invertMask)
    {
        // 以切塊與影像交集的四角與中心取樣；若全部都不是有效點，視為完全被遮罩。
        var x0 = Math.Max(0, tile.X);
        var y0 = Math.Max(0, tile.Y);
        var x1 = Math.Min(imageWidth, tile.X + tile.Width);
        var y1 = Math.Min(imageHeight, tile.Y + tile.Height);
        if (x1 <= x0 || y1 <= y0)
            return true;

        ViewPoint[] samples =
        [
            new(x0 + ViewGeometry.Epsilon, y0 + ViewGeometry.Epsilon),
            new(x1 - ViewGeometry.Epsilon, y0 + ViewGeometry.Epsilon),
            new(x1 - ViewGeometry.Epsilon, y1 - ViewGeometry.Epsilon),
            new(x0 + ViewGeometry.Epsilon, y1 - ViewGeometry.Epsilon),
            new((x0 + x1) / 2.0, (y0 + y1) / 2.0)
        ];

        return samples.All(p => !IsEffectivePoint(p.X, p.Y, masks, invertMask));
    }

    public static ViewMaskRegion CreateRectangle(double x0, double y0, double x1, double y1, ViewMaskMode mode)
    {
        ViewGeometry.EnsureFinite(x0, "遮罩 X0");
        ViewGeometry.EnsureFinite(y0, "遮罩 Y0");
        ViewGeometry.EnsureFinite(x1, "遮罩 X1");
        ViewGeometry.EnsureFinite(y1, "遮罩 Y1");
        var minX = Math.Min(x0, x1);
        var minY = Math.Min(y0, y1);
        var maxX = Math.Max(x0, x1);
        var maxY = Math.Max(y0, y1);
        if (maxX - minX < ViewGeometry.MinViewSize || maxY - minY < ViewGeometry.MinViewSize)
            throw new StudioException("遮罩矩形寬高必須大於 0。");

        return new ViewMaskRegion
        {
            Id = Guid.NewGuid().ToString("N"),
            Shape = ViewMaskShape.Rectangle,
            Mode = mode,
            Source = ViewMaskSource.Manual,
            Points =
            [
                new ViewPoint(minX, minY),
                new ViewPoint(maxX, minY),
                new ViewPoint(maxX, maxY),
                new ViewPoint(minX, maxY)
            ]
        };
    }

    public static ViewMaskRegion CreatePolygon(IReadOnlyList<ViewPoint> points, ViewMaskMode mode)
    {
        if (points is null || points.Count < 3)
            throw new StudioException("多邊形遮罩至少需要 3 個頂點。");
        foreach (var p in points)
        {
            ViewGeometry.EnsureFinite(p.X, "多邊形 X");
            ViewGeometry.EnsureFinite(p.Y, "多邊形 Y");
        }

        return new ViewMaskRegion
        {
            Id = Guid.NewGuid().ToString("N"),
            Shape = ViewMaskShape.Polygon,
            Mode = mode,
            Source = ViewMaskSource.Manual,
            Points = points.ToList()
        };
    }
}
