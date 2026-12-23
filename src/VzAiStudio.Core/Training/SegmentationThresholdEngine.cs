namespace VzAiStudio.Core.Training;

/// <summary>
/// 像素／區域／特徵閾值。區域閾值整塊保留或整塊刪除，不可把區域縮小。
/// 變更閾值時可只重算此引擎，不必重跑 GPU 推理。
/// </summary>
public static class SegmentationThresholdEngine
{
    public static ThresholdApplyResult Apply(
        ProbabilityMap map,
        SegmentationInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();

        int w = map.Width;
        int h = map.Height;
        var mask = new ushort[w * h];
        var score = new float[w * h];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                int bestC = 0;
                float best = map.NumClasses > 0 ? map.At(0, x, y) : 0;
                for (int c = 1; c < map.NumClasses; c++)
                {
                    float s = map.At(c, x, y);
                    if (s > best)
                    {
                        best = s;
                        bestC = c;
                    }
                }

                if (bestC > 0 && best >= config.PixelThreshold)
                {
                    mask[i] = (ushort)bestC;
                    score[i] = best;
                }
            }
        }

        var regions = ExtractRegions(mask, score, w, h);
        var kept = new List<PredictedRegion>();
        var output = new ushort[w * h];

        foreach (var region in regions)
        {
            if (region.Score < config.RegionThreshold)
                continue; // 整塊刪除

            var feature = config.FeatureThresholds.FirstOrDefault(f => f.ClassId == region.ClassId && f.Enabled);
            if (feature is not null)
            {
                if (region.Area < feature.MinArea || region.Area > feature.MaxArea)
                    continue;
                if (region.LongSide < feature.MinLongSide || region.LongSide > feature.MaxLongSide)
                    continue;
                if (region.ShortSide < feature.MinShortSide || region.ShortSide > feature.MaxShortSide)
                    continue;
            }

            kept.Add(region);
            foreach (var idx in region.PixelIndices)
                output[idx] = region.ClassId;
        }

        return new ThresholdApplyResult { Mask = output, Regions = kept };
    }

    public static List<PredictedRegion> ExtractRegions(ushort[] mask, float[] score, int width, int height)
    {
        var visited = new bool[mask.Length];
        var result = new List<PredictedRegion>();
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        var queue = new Queue<int>();

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int start = y * width + x;
                if (visited[start] || mask[start] == 0)
                    continue;

                ushort cls = mask[start];
                var pixels = new List<int>();
                queue.Enqueue(start);
                visited[start] = true;
                int minX = x, minY = y, maxX = x, maxY = y;
                double scoreSum = 0;

                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    pixels.Add(i);
                    int cx = i % width;
                    int cy = i / width;
                    scoreSum += score[i];
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cx > maxX) maxX = cx;
                    if (cy > maxY) maxY = cy;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dx[k];
                        int ny = cy + dy[k];
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                            continue;
                        int ni = ny * width + nx;
                        if (visited[ni] || mask[ni] != cls)
                            continue;
                        visited[ni] = true;
                        queue.Enqueue(ni);
                    }
                }

                int bw = maxX - minX + 1;
                int bh = maxY - minY + 1;
                result.Add(new PredictedRegion
                {
                    ClassId = (byte)cls,
                    Area = pixels.Count,
                    LongSide = Math.Max(bw, bh),
                    ShortSide = Math.Min(bw, bh),
                    Score = pixels.Count == 0 ? 0 : scoreSum / pixels.Count,
                    MinX = minX,
                    MinY = minY,
                    MaxX = maxX,
                    MaxY = maxY,
                    PixelIndices = pixels
                });
            }
        }

        return result;
    }
}
