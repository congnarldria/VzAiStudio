namespace VzAiStudio.Core.Factory;

/// <summary>工廠模式篩選。名稱、Tag、推理狀態、預測類別、得分、面積、檢出數。</summary>
public static class FactoryFilterEngine
{
    public static List<FactoryImageRecord> Apply(
        IEnumerable<FactoryImageRecord> images,
        FactoryFilterQuery query)
    {
        ArgumentNullException.ThrowIfNull(images);
        query ??= new FactoryFilterQuery();
        IEnumerable<FactoryImageRecord> q = images;

        if (!string.IsNullOrWhiteSpace(query.NameContains))
        {
            q = q.Where(i => i.FileName.Contains(query.NameContains.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (query.ImageTagIds.Count > 0)
        {
            q = q.Where(i => query.ImageTagIds.All(tag =>
                i.TagIds.Any(id => string.Equals(id, tag, StringComparison.OrdinalIgnoreCase))));
        }

        if (query.ViewTagIds.Count > 0)
        {
            q = q.Where(i => query.ViewTagIds.All(tag =>
                i.ViewTagIds.Any(id => string.Equals(id, tag, StringComparison.OrdinalIgnoreCase))));
        }

        if (query.Inferred is bool inferred)
            q = q.Where(i => i.Inferred == inferred);
        if (query.PredictedOk == true)
            q = q.Where(i => i.Inferred && i.PredictedOk);
        if (query.PredictedNg == true)
            q = q.Where(i => i.Inferred && !i.PredictedOk);
        if (!string.IsNullOrWhiteSpace(query.PredictedClass))
            q = q.Where(i => string.Equals(i.PredictedClass, query.PredictedClass, StringComparison.OrdinalIgnoreCase));
        if (query.MinScore is double minScore)
            q = q.Where(i => i.MaxScore >= minScore);
        if (query.MaxScore is double maxScore)
            q = q.Where(i => i.MaxScore <= maxScore);
        if (query.MinArea is double minArea)
            q = q.Where(i => i.TotalArea >= minArea);
        if (query.MaxArea is double maxArea)
            q = q.Where(i => i.TotalArea <= maxArea);
        if (query.MinDetectCount is int minCount)
            q = q.Where(i => i.DetectCount >= minCount);
        if (query.MaxDetectCount is int maxCount)
            q = q.Where(i => i.DetectCount <= maxCount);

        return q.ToList();
    }
}

/// <summary>依模組類型彙總工廠結果統計。</summary>
public static class FactoryStatisticsEngine
{
    public static List<FactoryStatRow> Build(string typeId, IEnumerable<FactoryDetectionItem> items)
    {
        var list = items.ToList();
        var dims = FactoryStatDimensions.ForType(typeId);
        var rows = new List<FactoryStatRow>();

        if (dims.Contains("類別"))
        {
            foreach (var group in list.GroupBy(i => string.IsNullOrWhiteSpace(i.ClassName) ? "（無類別）" : i.ClassName))
            {
                rows.Add(new FactoryStatRow
                {
                    Dimension = "類別",
                    Key = group.Key,
                    Count = group.Count()
                });
            }
        }

        if (dims.Contains("位置"))
            rows.Add(Numeric("位置", list.Select(i => Math.Sqrt(i.X * i.X + i.Y * i.Y))));
        if (dims.Contains("面積"))
            rows.Add(Numeric("面積", list.Select(i => i.Area)));
        if (dims.Contains("長邊"))
            rows.Add(Numeric("長邊", list.Select(i => i.LongSide)));
        if (dims.Contains("短邊"))
            rows.Add(Numeric("短邊", list.Select(i => i.ShortSide)));
        if (dims.Contains("寬度"))
            rows.Add(Numeric("寬度", list.Select(i => i.Width)));
        if (dims.Contains("高度"))
            rows.Add(Numeric("高度", list.Select(i => i.Height)));
        if (dims.Contains("角度"))
            rows.Add(Numeric("角度", list.Select(i => i.AngleDeg)));

        return rows;
    }

    private static FactoryStatRow Numeric(string dimension, IEnumerable<double> values)
    {
        var list = values.ToList();
        if (list.Count == 0)
            return new FactoryStatRow { Dimension = dimension, Key = "無資料" };
        return new FactoryStatRow
        {
            Dimension = dimension,
            Key = "彙總",
            Count = list.Count,
            Sum = list.Sum(),
            Min = list.Min(),
            Max = list.Max(),
            Mean = list.Average()
        };
    }
}

/// <summary>
/// 預測專用混淆矩陣：只有橫軸預測結果，沒有標注軸。
/// </summary>
public static class FactoryConfusionEngine
{
    public static FactoryConfusionMatrix Build(
        IReadOnlyList<FactoryImageRecord> images,
        IReadOnlyList<FactoryImageResult> results,
        FactoryFilterQuery? query,
        bool regionLevel,
        bool probability)
    {
        query ??= new FactoryFilterQuery();
        var filteredImages = FactoryFilterEngine.Apply(images, query);
        var idSet = filteredImages.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = new SortedDictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        if (regionLevel)
        {
            foreach (var result in results.Where(r => idSet.Contains(r.ImageId)))
            {
                foreach (var item in result.Items)
                {
                    var key = string.IsNullOrWhiteSpace(item.ClassName) ? "（無類別）" : item.ClassName;
                    labels[key] = labels.GetValueOrDefault(key) + 1;
                }
            }
        }
        else
        {
            foreach (var image in filteredImages.Where(i => i.Inferred))
            {
                var key = string.IsNullOrWhiteSpace(image.PredictedClass)
                    ? (image.PredictedOk ? "OK" : "NG")
                    : image.PredictedClass;
                labels[key] = labels.GetValueOrDefault(key) + 1;
            }
        }

        double total = labels.Values.Sum();
        var matrix = new FactoryConfusionMatrix
        {
            RegionLevel = regionLevel,
            Probability = probability,
            PredictedLabels = labels.Keys.ToList(),
            Total = (int)total
        };
        foreach (var value in labels.Values)
            matrix.Values.Add(probability && total > 0 ? value / total : value);
        return matrix;
    }
}
