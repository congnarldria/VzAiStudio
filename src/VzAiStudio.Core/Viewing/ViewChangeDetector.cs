namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 分類／非監督分類套用前的大幅改動偵測。
/// 預設：面積 IoU &lt; 0.75、角度差 &gt; 10°、視圖數變更、中心位移或寬高變化超過比例，即判定大幅改動。
/// </summary>
public static class ViewChangeDetector
{
    public const string WarningMessage =
        "請檢查視圖框的改動幅度是否過大，過大的改動幅度會導致後續模組遺失標註！是否繼續？";

    public static ViewChangeDetectionResult Detect(
        IReadOnlyList<ViewItem> previous,
        IReadOnlyList<ViewItem> current,
        ViewChangeThresholds? thresholds = null)
    {
        thresholds ??= new ViewChangeThresholds();
        previous ??= [];
        current ??= [];
        var details = new List<string>();

        if (previous.Count == 0)
        {
            return new ViewChangeDetectionResult
            {
                IsLargeChange = false,
                Summary = "尚無前次套用基準，本次套用將建立基準狀態。",
                Details = details
            };
        }

        if (previous.Count != current.Count)
        {
            details.Add($"視圖數量由 {previous.Count} 變為 {current.Count}。");
        }

        var used = new HashSet<int>();
        for (int i = 0; i < previous.Count; i++)
        {
            var prev = previous[i];
            int match = FindMatch(prev, current, used);
            if (match < 0)
            {
                details.Add($"前次視圖 {prev.ViewId} 在目前結果中找不到對應框。");
                continue;
            }

            used.Add(match);
            var cur = current[match];
            var iou = ViewGeometry.RotatedRectIoU(prev, cur);
            if (iou < thresholds.MinIoU)
                details.Add($"視圖 {cur.ViewId} 面積 IoU={iou:0.###}，低於閾值 {thresholds.MinIoU:0.###}。");

            var angle = ViewGeometry.AngleDeltaDeg(prev.AngleDeg, cur.AngleDeg);
            if (angle > thresholds.MaxAngleDeltaDeg)
                details.Add($"視圖 {cur.ViewId} 角度差 {angle:0.##}°，超過 {thresholds.MaxAngleDeltaDeg:0.##}°。");

            var (pw, ph) = ViewGeometry.EffectiveSize(prev);
            var (cw, ch) = ViewGeometry.EffectiveSize(cur);
            var sizeRef = Math.Max(Math.Max(pw, ph), ViewGeometry.MinViewSize);
            var shift = Math.Sqrt((prev.Cx - cur.Cx) * (prev.Cx - cur.Cx) + (prev.Cy - cur.Cy) * (prev.Cy - cur.Cy));
            if (shift / sizeRef > thresholds.MaxCenterShiftRatio)
                details.Add($"視圖 {cur.ViewId} 中心位移 {shift:0.##} px，相對尺寸比例 {shift / sizeRef:0.###}。");

            if (pw > 0 && Math.Abs(cw - pw) / pw > thresholds.MaxSizeChangeRatio)
                details.Add($"視圖 {cur.ViewId} 寬度由 {pw:0.##} 變為 {cw:0.##}。");
            if (ph > 0 && Math.Abs(ch - ph) / ph > thresholds.MaxSizeChangeRatio)
                details.Add($"視圖 {cur.ViewId} 高度由 {ph:0.##} 變為 {ch:0.##}。");
        }

        for (int i = 0; i < current.Count; i++)
        {
            if (!used.Contains(i) && previous.Count > 0)
                details.Add($"目前視圖 {current[i].ViewId} 是新增框。");
        }

        bool large = details.Count > 0;
        return new ViewChangeDetectionResult
        {
            IsLargeChange = large,
            Summary = large
                ? WarningMessage + "\n" + string.Join("\n", details)
                : "視圖改動幅度在允許範圍內。",
            Details = details
        };
    }

    public static ViewChangeDetectionResult DetectDocument(
        ViewConverterDocument document,
        ViewChangeThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var details = new List<string>();
        bool large = false;
        var imageIds = document.Images.Keys
            .Concat(document.LastApplied.Select(s => s.ImageId))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var imageId in imageIds)
        {
            var previous = document.LastApplied.FirstOrDefault(s =>
                string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase))?.Views ?? [];
            var current = document.Images.TryGetValue(imageId, out var state) ? state.Views : [];
            var one = Detect(previous, current, thresholds);
            if (one.IsLargeChange)
            {
                large = true;
                details.Add($"影像 {imageId}：");
                details.AddRange(one.Details);
            }
        }

        return new ViewChangeDetectionResult
        {
            IsLargeChange = large,
            Summary = large ? WarningMessage + "\n" + string.Join("\n", details) : "視圖改動幅度在允許範圍內。",
            Details = details
        };
    }

    private static int FindMatch(ViewItem previous, IReadOnlyList<ViewItem> current, HashSet<int> used)
    {
        for (int i = 0; i < current.Count; i++)
        {
            if (used.Contains(i))
                continue;
            if (string.Equals(current[i].ViewId, previous.ViewId, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        int best = -1;
        double bestIoU = -1;
        for (int i = 0; i < current.Count; i++)
        {
            if (used.Contains(i))
                continue;
            var iou = ViewGeometry.RotatedRectIoU(previous, current[i]);
            if (iou > bestIoU)
            {
                bestIoU = iou;
                best = i;
            }
        }

        return bestIoU >= 0.05 ? best : -1;
    }
}
