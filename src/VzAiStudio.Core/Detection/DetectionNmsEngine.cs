namespace VzAiStudio.Core.Detection;

/// <summary>
/// 檢測後處理：置信度、最小尺寸、NMS、最大目標數、按類別得分與特徵閾值。
/// 變更閾值時只重算此引擎，不重跑 GPU。
/// </summary>
public static class DetectionNmsEngine
{
    public static List<DetectionBox> Apply(IReadOnlyList<DetectionBox> raw, DetectionInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();

        var filtered = new List<DetectionBox>();
        foreach (var src in raw)
        {
            var box = src.Clone();
            box.Normalize();
            if (box.Score < config.ConfidenceThreshold)
                continue;
            if (box.LongSide < config.MinObjectSize || box.ShortSide < config.MinObjectSize)
                continue;

            var cls = config.ClassThresholds.FirstOrDefault(t => t.ClassId == box.ClassId);
            if (cls is not null)
            {
                if (box.Score < cls.ScoreThreshold)
                    continue;
                if (cls.FeatureEnabled)
                {
                    if (box.Area < cls.MinArea || box.Area > cls.MaxArea)
                        continue;
                    if (box.LongSide < cls.MinLongSide || box.LongSide > cls.MaxLongSide)
                        continue;
                    if (box.ShortSide < cls.MinShortSide || box.ShortSide > cls.MaxShortSide)
                        continue;
                }
            }

            filtered.Add(box);
        }

        var kept = new List<DetectionBox>();
        foreach (var group in filtered.GroupBy(b => b.ClassId))
        {
            var ordered = group.OrderByDescending(b => b.Score).ToList();
            var selected = new List<DetectionBox>();
            foreach (var cand in ordered)
            {
                if (selected.Any(s => DetectionBoxGeometry.IoU(s, cand) >= config.NmsIou))
                    continue;
                selected.Add(cand);
            }

            kept.AddRange(selected);
        }

        return kept
            .OrderByDescending(b => b.Score)
            .Take(config.MaxObjects)
            .ToList();
    }
}
