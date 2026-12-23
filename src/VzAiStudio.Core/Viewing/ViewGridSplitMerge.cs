using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 網格劃分與合併。劃分支援正間隔留隙與負間隔重疊；合併取全部四角頂點的外接矩形。
/// </summary>
public static class ViewGridSplitMerge
{
    public static IReadOnlyList<ViewItem> Split(
        ViewItem source,
        int cols,
        int rows,
        double gapX,
        double gapY,
        string transformGroupId)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (cols < 1 || rows < 1)
            throw new StudioException("劃分的橫向數量與縱向數量都必須大於或等於 1。");
        ViewGeometry.EnsureFinite(gapX, "橫向間隔");
        ViewGeometry.EnsureFinite(gapY, "縱向間隔");

        var (srcW, srcH) = ViewGeometry.EffectiveSize(source);
        if (srcW <= 0 || srcH <= 0)
            throw new StudioException("來源視圖有效寬高必須大於 0，無法劃分。");

        var cellW = (srcW - (cols - 1) * gapX) / cols;
        var cellH = (srcH - (rows - 1) * gapY) / rows;
        if (cellW <= 0 || cellH <= 0)
            throw new StudioException("劃分後視圖寬高必須大於 0。請減少間隔或增加來源視圖尺寸。");

        var rad = ViewGeometry.DegToRad(source.AngleDeg);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var result = new List<ViewItem>(cols * rows);
        var originLocalX = -srcW / 2.0 + cellW / 2.0;
        var originLocalY = -srcH / 2.0 + cellH / 2.0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var lx = originLocalX + c * (cellW + gapX);
                var ly = originLocalY + r * (cellH + gapY);
                result.Add(new ViewItem
                {
                    ViewId = Guid.NewGuid().ToString("N"),
                    TransformGroupId = transformGroupId,
                    Cx = source.Cx + lx * cos - ly * sin,
                    Cy = source.Cy + lx * sin + ly * cos,
                    Width = cellW,
                    Height = cellH,
                    AngleDeg = source.AngleDeg,
                    ErodeDilate = 0,
                    Source = ViewSourceKind.Split,
                    ViewTagIds = source.ViewTagIds?.ToList() ?? []
                });
            }
        }

        return result;
    }

    public static ViewItem Merge(IReadOnlyList<ViewItem> views, string transformGroupId)
    {
        if (views is null || views.Count < 2)
            throw new StudioException("合併至少需要選取 2 個視圖。");

        var corners = new List<ViewPoint>();
        foreach (var view in views)
        {
            var (w, h) = ViewGeometry.EffectiveSize(view);
            if (w <= 0 || h <= 0)
                throw new StudioException("含有無效寬高的視圖，無法合併。");
            corners.AddRange(ViewGeometry.GetCorners(view.Cx, view.Cy, w, h, view.AngleDeg));
        }

        var box = ViewGeometry.BoundsOf(corners);
        if (box.Width <= 0 || box.Height <= 0)
            throw new StudioException("合併後外接矩形寬高必須大於 0。");

        var tags = views.SelectMany(v => v.ViewTagIds ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new ViewItem
        {
            ViewId = Guid.NewGuid().ToString("N"),
            TransformGroupId = transformGroupId,
            Cx = box.Cx,
            Cy = box.Cy,
            Width = box.Width,
            Height = box.Height,
            AngleDeg = 0,
            ErodeDilate = 0,
            Source = ViewSourceKind.Merged,
            ViewTagIds = tags
        };
    }
}
