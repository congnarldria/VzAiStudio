namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 標注篩選與分佈統計。直方圖桶與總數一致性都在 Core 計算。
/// </summary>
public static class AnnotationQueryEngine
{
    public static List<AnnotationComponentInfo> Filter(
        IEnumerable<AnnotationComponentInfo> components,
        AnnotationFilterCriteria criteria,
        IReadOnlyDictionary<string, SegmentationImageRecord>? images = null)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var list = new List<AnnotationComponentInfo>();
        foreach (var item in components)
        {
            if (criteria.ClassId is not null && item.Layer == AnnotationLayerType.Defect && item.ClassId != criteria.ClassId.Value)
                continue;
            // 類別屬性篩選：NG 缺陷、OK／背景、重點學習區、不學習區或自訂屬性。
            if (!LabelClassAttributes.Matches(item, criteria.ClassAttribute))
                continue;
            if (!MatchCollection(item, criteria.Collection, images))
                continue;
            if (!InRange(item.X, criteria.MinX, criteria.MaxX))
                continue;
            if (!InRange(item.Y, criteria.MinY, criteria.MaxY))
                continue;
            if (!InRange(item.Width, criteria.MinWidth, criteria.MaxWidth))
                continue;
            if (!InRange(item.Height, criteria.MinHeight, criteria.MaxHeight))
                continue;
            if (!InRange(item.AngleDeg, criteria.MinAngle, criteria.MaxAngle))
                continue;
            if (criteria.MinArea is not null && item.Area < criteria.MinArea.Value)
                continue;
            if (criteria.MaxArea is not null && item.Area > criteria.MaxArea.Value)
                continue;
            list.Add(item);
        }

        return list;
    }

    /// <summary>
    /// 建立標注分佈統計。位置統計包含舊版四象限、3×3 九宮格與 X／Y 相對位置區間。
    /// 原圖寬或高未知（小於等於 0）時，該方向改以實際標注座標範圍（外接框右／下緣與中心的最大值）作為 100% 基準。
    /// </summary>
    public static AnnotationDistributionReport BuildDistribution(
        IReadOnlyList<AnnotationComponentInfo> components,
        int imageWidth,
        int imageHeight,
        int histogramBins = 10,
        int gridSize = 8,
        int axisBins = 10)
    {
        histogramBins = Math.Clamp(histogramBins, 2, 64);
        gridSize = Math.Clamp(gridSize, 2, 32);
        axisBins = Math.Clamp(axisBins, 2, 50);

        var report = new AnnotationDistributionReport
        {
            TotalComponents = components.Count
        };

        foreach (var group in components.GroupBy(c => c.Layer == AnnotationLayerType.Defect ? c.ClassName : c.ClassName)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            report.ClassDistribution.Add(new HistogramBucket
            {
                Label = group.Key,
                Count = group.Count()
            });
        }

        // 位置基準：已知原圖尺寸就用原圖尺寸，未知時回退到標注座標範圍。
        double refWidth = ResolveReference(components, imageWidth, horizontal: true, out bool extentX);
        double refHeight = ResolveReference(components, imageHeight, horizontal: false, out bool extentY);
        report.PositionReferenceWidth = refWidth;
        report.PositionReferenceHeight = refHeight;
        report.PositionUsedAnnotationExtentX = extentX;
        report.PositionUsedAnnotationExtentY = extentY;
        report.PositionBasisText = BuildBasisText(refWidth, refHeight, extentX, extentY);

        var grid = new int[gridSize * gridSize];
        var quadrants = new int[4];
        var nine = new int[9];
        var xBins = new int[axisBins];
        var yBins = new int[axisBins];
        foreach (var item in components)
        {
            double rx = Relative(item.CenterX, refWidth);
            double ry = Relative(item.CenterY, refHeight);
            int gx = BinIndex(rx, gridSize);
            int gy = BinIndex(ry, gridSize);
            grid[gy * gridSize + gx]++;
            int qx = rx < 0.5 ? 0 : 1;
            int qy = ry < 0.5 ? 0 : 1;
            quadrants[qy * 2 + qx]++;
            nine[BinIndex(ry, 3) * 3 + BinIndex(rx, 3)]++;
            xBins[BinIndex(rx, axisBins)]++;
            yBins[BinIndex(ry, axisBins)]++;
        }

        for (int y = 0; y < gridSize; y++)
        {
            for (int x = 0; x < gridSize; x++)
            {
                report.PositionGrid.Add(new HistogramBucket
                {
                    Label = $"格({x},{y})",
                    RangeStart = x,
                    RangeEnd = y,
                    Count = grid[y * gridSize + x]
                });
            }
        }

        string[] qNames = ["左上", "右上", "左下", "右下"];
        for (int i = 0; i < 4; i++)
        {
            report.Quadrants.Add(new HistogramBucket { Label = qNames[i], Count = quadrants[i], Percent = Percent(quadrants[i], components.Count) });
        }

        string[] nineNames = ["左上", "中上", "右上", "左中", "中央", "右中", "左下", "中下", "右下"];
        for (int i = 0; i < 9; i++)
        {
            report.NineGrid.Add(new HistogramBucket
            {
                Label = nineNames[i],
                RangeStart = i % 3,
                RangeEnd = i / 3,
                Count = nine[i],
                Percent = Percent(nine[i], components.Count)
            });
        }

        FillAxisBins(report.PositionXBins, xBins, "X", components.Count);
        FillAxisBins(report.PositionYBins, yBins, "Y", components.Count);

        report.WidthHistogram = BuildNumericHistogram(components.Select(c => c.Width), histogramBins, "寬");
        report.HeightHistogram = BuildNumericHistogram(components.Select(c => c.Height), histogramBins, "高");
        report.AngleHistogram = BuildNumericHistogram(components.Select(c => c.AngleDeg), histogramBins, "角度");
        report.AreaHistogram = BuildNumericHistogram(components.Select(c => (double)c.Area), histogramBins, "面積");
        return report;
    }

    /// <summary>決定位置統計的參考尺寸。</summary>
    private static double ResolveReference(
        IReadOnlyList<AnnotationComponentInfo> components,
        int imageSize,
        bool horizontal,
        out bool usedExtent)
    {
        if (imageSize > 0)
        {
            usedExtent = false;
            return imageSize;
        }

        usedExtent = true;
        double extent = 0;
        foreach (var item in components)
        {
            // 以標注外接框的右緣／下緣與中心座標取最大值，確保所有標注都落在 0～100% 內。
            double edge = horizontal ? item.X + item.Width : item.Y + item.Height;
            double center = horizontal ? item.CenterX : item.CenterY;
            extent = Math.Max(extent, Math.Max(edge, center));
        }

        return extent > 0 ? extent : 1;
    }

    private static string BuildBasisText(double refWidth, double refHeight, bool extentX, bool extentY)
    {
        string x = extentX
            ? $"X 方向原圖寬度未知，改以標注座標範圍 {refWidth:0.##} 像素為 100%"
            : $"X 方向以原圖寬度 {refWidth:0.##} 像素為 100%";
        string y = extentY
            ? $"Y 方向原圖高度未知，改以標注座標範圍 {refHeight:0.##} 像素為 100%"
            : $"Y 方向以原圖高度 {refHeight:0.##} 像素為 100%";
        return $"位置基準：{x}；{y}。位置以各標注的中心座標歸類。";
    }

    private static double Relative(double coordinate, double reference)
    {
        if (reference <= 0 || double.IsNaN(coordinate))
            return 0;
        return Math.Clamp(coordinate / reference, 0, 1);
    }

    /// <summary>把 0～1 的相對座標分到 bins 個區間；剛好落在邊界上的座標歸入右側／下側區間，1.0 歸入最後一格。</summary>
    private static int BinIndex(double relative, int bins)
        => Math.Clamp((int)Math.Floor(relative * bins + 1e-9), 0, bins - 1);

    private static double Percent(int count, int total)
        => total <= 0 ? 0 : Math.Round(count * 100.0 / total, 2);

    private static void FillAxisBins(List<HistogramBucket> target, int[] counts, string axis, int total)
    {
        int bins = counts.Length;
        for (int i = 0; i < bins; i++)
        {
            double start = i * 100.0 / bins;
            double end = (i + 1) * 100.0 / bins;
            target.Add(new HistogramBucket
            {
                Label = $"{axis} {start:0.#}%～{end:0.#}%",
                RangeStart = start,
                RangeEnd = end,
                Count = counts[i],
                Percent = Percent(counts[i], total)
            });
        }
    }
    public static int HistogramTotal(IEnumerable<HistogramBucket> buckets) => buckets.Sum(b => b.Count);

    private static List<HistogramBucket> BuildNumericHistogram(IEnumerable<double> values, int bins, string prefix)
    {
        var list = values.ToList();
        var buckets = new List<HistogramBucket>(bins);
        if (list.Count == 0)
        {
            for (int i = 0; i < bins; i++)
                buckets.Add(new HistogramBucket { Label = $"{prefix}{i + 1}", Count = 0 });
            return buckets;
        }

        double min = list.Min();
        double max = list.Max();
        if (Math.Abs(max - min) < 1e-9)
            max = min + 1;
        double step = (max - min) / bins;
        var counts = new int[bins];
        foreach (var v in list)
        {
            int idx = (int)((v - min) / step);
            if (idx >= bins) idx = bins - 1;
            if (idx < 0) idx = 0;
            counts[idx]++;
        }

        for (int i = 0; i < bins; i++)
        {
            double start = min + i * step;
            double end = i == bins - 1 ? max : start + step;
            buckets.Add(new HistogramBucket
            {
                Label = $"{prefix} {start:0.##}～{end:0.##}",
                RangeStart = start,
                RangeEnd = end,
                Count = counts[i]
            });
        }

        return buckets;
    }

    private static bool MatchCollection(
        AnnotationComponentInfo item,
        AnnotationCollectionKind collection,
        IReadOnlyDictionary<string, SegmentationImageRecord>? images)
    {
        if (collection == AnnotationCollectionKind.Any)
            return true;
        if (collection == AnnotationCollectionKind.FocusLearning)
            return item.Layer == AnnotationLayerType.FocusLearning;
        if (collection == AnnotationCollectionKind.Ignore)
            return item.Layer == AnnotationLayerType.Ignore;

        SegmentationImageStatus status = SegmentationImageStatus.Unlabeled;
        if (images is not null && images.TryGetValue(item.ImageId, out var record))
            status = record.Status;

        return collection switch
        {
            AnnotationCollectionKind.Ok => status == SegmentationImageStatus.Ok,
            AnnotationCollectionKind.Ng => status == SegmentationImageStatus.Ng,
            AnnotationCollectionKind.Unlabeled => status == SegmentationImageStatus.Unlabeled,
            _ => true
        };
    }

    private static bool InRange(double value, double? min, double? max)
    {
        if (min is not null && value < min.Value)
            return false;
        if (max is not null && value > max.Value)
            return false;
        return true;
    }
}
