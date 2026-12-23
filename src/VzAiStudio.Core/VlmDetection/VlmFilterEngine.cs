using VzAiStudio.Core.Detection;

namespace VzAiStudio.Core.VlmDetection;

/// <summary>
/// VLM 過濾：每類分數閾值、NMS IoU、最小／最大面積、長寬比、Top-N。
/// 變更過濾參數時只重算此引擎，絕不重跑 GPU 或 VLM API。
/// </summary>
public static class VlmFilterEngine
{
    public static List<VlmBox> Apply(IReadOnlyList<VlmBox> raw, VlmInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();

        var filtered = new List<VlmBox>();
        foreach (var src in raw)
        {
            var box = src.Clone();
            box.Normalize();
            var cls = config.ClassFilters.FirstOrDefault(t => t.ClassId == box.ClassId);
            double scoreThr = cls?.ScoreThreshold ?? 0.3;
            if (box.Score < scoreThr)
                continue;
            if (box.Area < config.MinArea || box.Area > config.MaxArea)
                continue;
            if (config.MinAspectRatio > 0 && box.AspectRatio < config.MinAspectRatio)
                continue;
            if (config.MaxAspectRatio > 0 && box.AspectRatio > config.MaxAspectRatio)
                continue;
            filtered.Add(box);
        }

        var kept = new List<VlmBox>();
        foreach (var group in filtered.GroupBy(b => b.ClassId))
        {
            var ordered = group.OrderByDescending(b => b.Score).ToList();
            var selected = new List<VlmBox>();
            foreach (var cand in ordered)
            {
                if (selected.Any(s => IoU(s, cand) >= config.NmsIou))
                    continue;
                selected.Add(cand);
            }

            kept.AddRange(selected);
        }

        return kept.OrderByDescending(b => b.Score).Take(config.TopN).ToList();
    }

    public static double IoU(VlmBox a, VlmBox b) =>
        DetectionBoxGeometry.IoU(a.ToDetectionBox(), b.ToDetectionBox());
}
