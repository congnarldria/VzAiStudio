using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 分割自動切分：決定性產生有序切塊，並提供 TileToImage／ImageToTile 座標互轉。
/// 這是 VzAiStudio 自有演算法，不是其他工業視覺軟體的內部實作。
/// </summary>
public static class AutoTilingEngine
{
    public static AutoSplitPreview Preview(
        double imageWidth,
        double imageHeight,
        AutoSplitSettings settings,
        IReadOnlyList<ViewMaskRegion>? masks = null,
        bool invertMask = false)
    {
        var tiles = Generate(imageWidth, imageHeight, settings, masks, invertMask);
        var cols = tiles.Count == 0 ? 0 : tiles.Max(t => t.Col) + 1;
        var rows = tiles.Count == 0 ? 0 : tiles.Max(t => t.Row) + 1;
        var overlapX = ResolveOverlap(settings.TileWidth, settings);
        var overlapY = ResolveOverlap(settings.TileHeight, settings);
        var boundary = DescribeBoundary(settings.BoundaryMode);
        return new AutoSplitPreview
        {
            TileCount = tiles.Count,
            Columns = cols,
            Rows = rows,
            OverlapXPx = overlapX,
            OverlapYPx = overlapY,
            BoundaryDescription = boundary,
            SummaryText = $"切塊 {tiles.Count} 個（{cols} 欄 × {rows} 列），重疊 X={overlapX:0.##} px、Y={overlapY:0.##} px。{boundary}",
            Tiles = tiles
        };
    }

    public static IReadOnlyList<AutoSplitTile> Generate(
        double imageWidth,
        double imageHeight,
        AutoSplitSettings settings,
        IReadOnlyList<ViewMaskRegion>? masks = null,
        bool invertMask = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateImageAndTile(imageWidth, imageHeight, settings);

        var overlapX = ResolveOverlap(settings.TileWidth, settings);
        var overlapY = ResolveOverlap(settings.TileHeight, settings);
        var xs = TileAxis(imageWidth, settings.TileWidth, overlapX, settings.BoundaryMode);
        var ys = TileAxis(imageHeight, settings.TileHeight, overlapY, settings.BoundaryMode);

        var tiles = new List<AutoSplitTile>();
        for (int r = 0; r < ys.Count; r++)
        {
            for (int c = 0; c < xs.Count; c++)
            {
                var tile = new AutoSplitTile
                {
                    Row = r,
                    Col = c,
                    X = xs[c].Start,
                    Y = ys[r].Start,
                    Width = xs[c].Size,
                    Height = ys[r].Size,
                    PadRight = xs[c].Pad,
                    PadBottom = ys[r].Pad
                };

                if (settings.SkipFullyMasked && masks is { Count: > 0 } &&
                    ViewMaskEngine.IsTileFullyMasked(tile, imageWidth, imageHeight, masks, invertMask))
                {
                    continue;
                }

                tiles.Add(tile);
            }
        }

        return tiles;
    }

    /// <summary>切塊局部座標轉回原圖座標。</summary>
    public static ViewPoint TileToImage(AutoSplitTile tile, double localX, double localY)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ViewGeometry.EnsureFinite(localX, "切塊局部 X");
        ViewGeometry.EnsureFinite(localY, "切塊局部 Y");
        return new ViewPoint(tile.X + localX, tile.Y + localY);
    }

    /// <summary>
    /// 原圖座標轉切塊局部座標。若點落在多個重疊切塊，回傳列／欄索引最小者。
    /// </summary>
    public static bool ImageToTile(
        IReadOnlyList<AutoSplitTile> tiles,
        double imageX,
        double imageY,
        out AutoSplitTile? tile,
        out double localX,
        out double localY)
    {
        tile = null;
        localX = 0;
        localY = 0;
        ViewGeometry.EnsureFinite(imageX, "影像 X");
        ViewGeometry.EnsureFinite(imageY, "影像 Y");

        foreach (var candidate in tiles.OrderBy(t => t.Row).ThenBy(t => t.Col))
        {
            if (imageX + ViewGeometry.Epsilon < candidate.X ||
                imageY + ViewGeometry.Epsilon < candidate.Y ||
                imageX > candidate.X + candidate.Width + ViewGeometry.Epsilon ||
                imageY > candidate.Y + candidate.Height + ViewGeometry.Epsilon)
            {
                continue;
            }

            tile = candidate;
            localX = imageX - candidate.X;
            localY = imageY - candidate.Y;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 驗證 ShiftIn／IncludePartial 對有效影像範圍無漏蓋。
    /// 以列區間聯集檢查，避免超大圖逐點掃描過慢。
    /// </summary>
    public static bool CoversImageWithoutGap(
        double imageWidth,
        double imageHeight,
        IReadOnlyList<AutoSplitTile> tiles,
        AutoSplitBoundaryMode mode)
    {
        if (mode == AutoSplitBoundaryMode.PadHint)
            return true;
        if (imageWidth <= 0 || imageHeight <= 0)
            return false;

        // 以 1 像素列掃描：每一列的 X 區間聯集必須覆蓋 [0, imageWidth)。
        int rows = Math.Max(1, (int)Math.Ceiling(imageHeight));
        int cols = Math.Max(1, (int)Math.Ceiling(imageWidth));
        // 大圖改抽樣列，但仍檢查首列、末列與均勻間隔，並對每列做區間聯集。
        var rowSamples = SampleIndices(rows, maxSamples: 256);
        foreach (var yIndex in rowSamples)
        {
            double y = Math.Min(imageHeight - ViewGeometry.Epsilon, yIndex + 0.5);
            if (!CoversSpan(tiles, y, imageWidth, horizontal: true))
                return false;
        }

        var colSamples = SampleIndices(cols, maxSamples: 256);
        foreach (var xIndex in colSamples)
        {
            double x = Math.Min(imageWidth - ViewGeometry.Epsilon, xIndex + 0.5);
            if (!CoversSpan(tiles, x, imageHeight, horizontal: false))
                return false;
        }

        return true;
    }

    public static double ResolveOverlap(double tileSize, AutoSplitSettings settings)
    {
        ViewGeometry.EnsureFinite(settings.Overlap, "重疊度");
        ViewGeometry.EnsureFinite(tileSize, "切塊尺寸");
        if (tileSize <= 0)
            throw new StudioException("切塊寬高必須大於 0。");

        double overlapPx = settings.OverlapUnit == AutoSplitOverlapUnit.Percent
            ? settings.Overlap / 100.0 * tileSize
            : settings.Overlap;

        if (overlapPx < 0 || overlapPx >= tileSize)
            throw new StudioException("重疊度必須滿足 0 ≤ overlap < 切塊尺寸。");
        return overlapPx;
    }

    private static void ValidateImageAndTile(double imageWidth, double imageHeight, AutoSplitSettings settings)
    {
        ViewGeometry.EnsureFinite(imageWidth, "影像寬");
        ViewGeometry.EnsureFinite(imageHeight, "影像高");
        if (imageWidth <= 0 || imageHeight <= 0)
            throw new StudioException("影像寬高必須大於 0，無法自動切分。");
        if (settings.TileWidth <= 0 || settings.TileHeight <= 0)
            throw new StudioException("切塊寬高必須大於 0。");
        ViewGeometry.EnsureFinite(settings.TileWidth, "切塊寬");
        ViewGeometry.EnsureFinite(settings.TileHeight, "切塊高");
        ResolveOverlap(settings.TileWidth, settings);
        ResolveOverlap(settings.TileHeight, settings);
    }

    private readonly record struct AxisTile(double Start, double Size, double Pad);

    private static List<AxisTile> TileAxis(double imageSize, double tileSize, double overlap, AutoSplitBoundaryMode mode)
    {
        var stride = tileSize - overlap;
        if (stride <= ViewGeometry.Epsilon)
            throw new StudioException("切塊步距必須大於 0。");

        var result = new List<AxisTile>();
        if (imageSize <= tileSize + ViewGeometry.Epsilon)
        {
            if (mode == AutoSplitBoundaryMode.PadHint)
                result.Add(new AxisTile(0, tileSize, Math.Max(0, tileSize - imageSize)));
            else
                result.Add(new AxisTile(0, imageSize, 0));
            return result;
        }

        double x = 0;
        while (true)
        {
            if (mode == AutoSplitBoundaryMode.IncludePartial)
            {
                var size = Math.Min(tileSize, imageSize - x);
                if (size <= ViewGeometry.Epsilon)
                    break;
                result.Add(new AxisTile(x, size, 0));
                if (x + size >= imageSize - ViewGeometry.Epsilon)
                    break;
                x += stride;
                if (x >= imageSize - ViewGeometry.Epsilon)
                    break;
            }
            else if (mode == AutoSplitBoundaryMode.ShiftIn)
            {
                if (x + tileSize >= imageSize - ViewGeometry.Epsilon)
                {
                    var start = Math.Max(0, imageSize - tileSize);
                    if (result.Count == 0 || Math.Abs(result[^1].Start - start) > ViewGeometry.Epsilon)
                        result.Add(new AxisTile(start, tileSize, 0));
                    break;
                }

                result.Add(new AxisTile(x, tileSize, 0));
                x += stride;
            }
            else
            {
                var pad = Math.Max(0, x + tileSize - imageSize);
                result.Add(new AxisTile(x, tileSize, pad));
                if (x + tileSize >= imageSize - ViewGeometry.Epsilon)
                    break;
                x += stride;
            }

            if (result.Count > 1_000_000)
                throw new StudioException("自動切分產生過多切塊，已中止。");
        }

        return result;
    }

    private static string DescribeBoundary(AutoSplitBoundaryMode mode) => mode switch
    {
        AutoSplitBoundaryMode.ShiftIn => "邊界策略：靠邊內縮，切塊保持固定大小。",
        AutoSplitBoundaryMode.IncludePartial => "邊界策略：保留邊緣餘塊。",
        AutoSplitBoundaryMode.PadHint => "邊界策略：固定大小並標記需補邊尺寸。",
        _ => "邊界策略：未知。"
    };

    private static IEnumerable<int> SampleIndices(int count, int maxSamples)
    {
        if (count <= maxSamples)
        {
            for (int i = 0; i < count; i++)
                yield return i;
            yield break;
        }

        yield return 0;
        for (int i = 1; i < maxSamples - 1; i++)
            yield return (int)Math.Round(i * (count - 1) / (double)(maxSamples - 1));
        yield return count - 1;
    }

    private static bool CoversSpan(IReadOnlyList<AutoSplitTile> tiles, double fixedCoord, double span, bool horizontal)
    {
        var intervals = new List<(double A, double B)>();
        foreach (var tile in tiles)
        {
            if (horizontal)
            {
                if (fixedCoord + ViewGeometry.Epsilon < tile.Y || fixedCoord > tile.Y + tile.Height + ViewGeometry.Epsilon)
                    continue;
                intervals.Add((tile.X, tile.X + tile.Width));
            }
            else
            {
                if (fixedCoord + ViewGeometry.Epsilon < tile.X || fixedCoord > tile.X + tile.Width + ViewGeometry.Epsilon)
                    continue;
                intervals.Add((tile.Y, tile.Y + tile.Height));
            }
        }

        if (intervals.Count == 0)
            return false;

        intervals.Sort((p, q) => p.A.CompareTo(q.A));
        double covered = 0;
        foreach (var (a, b) in intervals)
        {
            if (b < covered - ViewGeometry.Epsilon)
                continue;
            if (a > covered + 1e-6)
                return false;
            covered = Math.Max(covered, b);
            if (covered >= span - 1e-6)
                return true;
        }

        return covered >= span - 1e-6;
    }
}
