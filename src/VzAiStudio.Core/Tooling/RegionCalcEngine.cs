namespace VzAiStudio.Core.Tooling;

/// <summary>區域布林運算與特徵篩選。以掃描光柵化取得乾淨外輪廓與面積。</summary>
public static class RegionCalcEngine
{
    public static List<VisionRegion> Combine(
        IReadOnlyList<VisionRegion> left,
        IReadOnlyList<VisionRegion> right,
        RegionBooleanOp op,
        int width,
        int height,
        string className = "計算區域")
    {
        var a = VisionGeometry.RasterizeRegions(left, width, height);
        var b = VisionGeometry.RasterizeRegions(right, width, height);
        var dest = new byte[a.Length];
        for (int i = 0; i < dest.Length; i++)
        {
            bool av = a[i] != 0;
            bool bv = b[i] != 0;
            dest[i] = op switch
            {
                RegionBooleanOp.Union => av || bv ? (byte)1 : (byte)0,
                RegionBooleanOp.Intersection => av && bv ? (byte)1 : (byte)0,
                RegionBooleanOp.Difference => av && !bv ? (byte)1 : (byte)0,
                RegionBooleanOp.Xor => av ^ bv ? (byte)1 : (byte)0,
                _ => 0
            };
        }

        return VisionGeometry.MaskToRegions(dest, width, height, gray: null, className, ConnectivityKind.Eight);
    }

    public static List<VisionRegion> CombineMany(
        IReadOnlyList<IReadOnlyList<VisionRegion>> groups,
        RegionBooleanOp op,
        int width,
        int height)
    {
        if (groups.Count == 0)
            return [];
        var acc = groups[0].ToList();
        for (int i = 1; i < groups.Count; i++)
            acc = Combine(acc, groups[i], op, width, height);
        return acc;
    }

    public static List<VisionRegion> Filter(IEnumerable<VisionRegion> regions, VisionToolDocument document)
    {
        var list = new List<VisionRegion>();
        foreach (var region in regions)
        {
            if (!string.IsNullOrWhiteSpace(document.FilterClassName) &&
                !string.Equals(region.ClassName, document.FilterClassName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!document.FilterArea.Accept(region.Area))
                continue;
            if (!document.FilterLongSide.Accept(region.LongSide))
                continue;
            if (!document.FilterShortSide.Accept(region.ShortSide))
                continue;
            if (!document.FilterRoundness.Accept(region.Roundness))
                continue;
            if (!document.FilterMinX.Accept(region.MinX))
                continue;
            if (!document.FilterMinY.Accept(region.MinY))
                continue;
            if (!document.FilterMaxX.Accept(region.MaxX))
                continue;
            if (!document.FilterMaxY.Accept(region.MaxY))
                continue;
            list.Add(region);
        }

        return list;
    }

    public static VisionToolImageResult Run(
        VisionToolDocument document,
        IReadOnlyList<IReadOnlyList<VisionRegion>> upstream,
        int width,
        int height,
        string imageId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var groups = new List<IReadOnlyList<VisionRegion>>();
        foreach (var g in upstream)
            groups.Add(g);
        if (document.ManualRegions.Count > 0)
            groups.Add(document.ManualRegions);

        List<VisionRegion> combined;
        if (groups.Count == 0)
            combined = [];
        else if (groups.Count == 1)
            combined = groups[0].Select(r => r.Clone()).ToList();
        else
            combined = CombineMany(groups, document.BooleanOp, width, height);

        var filtered = Filter(combined, document);
        sw.Stop();
        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = true,
            Regions = filtered,
            RegionCount = filtered.Count,
            TotalArea = filtered.Sum(r => r.Area),
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = $"區域計算完成：{filtered.Count} 個區域，總面積 {filtered.Sum(r => r.Area):0}，耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
        };
    }
}
