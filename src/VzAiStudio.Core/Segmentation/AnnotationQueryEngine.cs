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

    public static AnnotationDistributionReport BuildDistribution(
        IReadOnlyList<AnnotationComponentInfo> components,
        int imageWidth,
        int imageHeight,
        int histogramBins = 10,
        int gridSize = 8)
    {
        histogramBins = Math.Clamp(histogramBins, 2, 64);
        gridSize = Math.Clamp(gridSize, 2, 32);
        imageWidth = Math.Max(1, imageWidth);
        imageHeight = Math.Max(1, imageHeight);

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

        var grid = new int[gridSize * gridSize];
        var quadrants = new int[4];
        foreach (var item in components)
        {
            int gx = Math.Clamp((int)(item.CenterX / imageWidth * gridSize), 0, gridSize - 1);
            int gy = Math.Clamp((int)(item.CenterY / imageHeight * gridSize), 0, gridSize - 1);
            grid[gy * gridSize + gx]++;
            int qx = item.CenterX < imageWidth / 2.0 ? 0 : 1;
            int qy = item.CenterY < imageHeight / 2.0 ? 0 : 1;
            quadrants[qy * 2 + qx]++;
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
            report.Quadrants.Add(new HistogramBucket { Label = qNames[i], Count = quadrants[i] });
        }

        report.WidthHistogram = BuildNumericHistogram(components.Select(c => c.Width), histogramBins, "寬");
        report.HeightHistogram = BuildNumericHistogram(components.Select(c => c.Height), histogramBins, "高");
        report.AngleHistogram = BuildNumericHistogram(components.Select(c => c.AngleDeg), histogramBins, "角度");
        report.AreaHistogram = BuildNumericHistogram(components.Select(c => (double)c.Area), histogramBins, "面積");
        return report;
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
