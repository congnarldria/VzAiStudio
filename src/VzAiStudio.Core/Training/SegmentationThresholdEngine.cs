using System.Runtime.CompilerServices;
namespace VzAiStudio.Core.Training;

/// <summary>
/// 像素／區域／特徵閾值。區域閾值整塊保留或整塊刪除，不可把區域縮小。
/// 變更閾值時可只重算此引擎，不必重跑 GPU 推理。
/// </summary>
public static class SegmentationThresholdEngine
{
    public static ThresholdApplyResult Apply(
        ProbabilityMap map,
        SegmentationInferConfig config) => Apply(map, config, null);

    /// <summary>
    /// 套用像素／區域／特徵閾值與 P0-1 後處理。
    /// <paramref name="gray"/> 為與機率圖同尺寸的原圖灰階（可為 null；為 null 時略過背景灰階差條件）。
    /// </summary>
    public static ThresholdApplyResult Apply(
        ProbabilityMap map,
        SegmentationInferConfig config,
        byte[]? gray)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();

        int w = map.Width;
        int h = map.Height;
        // 內部工作緩衝改由陣列池租借，減少每次後處理的大型配置與 GC 停頓；內容不回傳給呼叫端。
        int pixels0 = w * h;
        var mask = System.Buffers.ArrayPool<ushort>.Shared.Rent(pixels0);
        var score = System.Buffers.ArrayPool<float>.Shared.Rent(pixels0);
        Array.Clear(mask, 0, pixels0);
        Array.Clear(score, 0, pixels0);
        int[]? stamp = null;
        try
        {

// 直接以線性索引讀取機率圖（等同 map.At(c, x, y)），結果與舊版完全相同。
        var scores = map.Scores;
        int pixels = w * h;
        int classes = map.NumClasses;
        bool scoresOk = scores.Length >= classes * pixels;
        bool classThreshold = config.LabelDecisionMode == SegmentationLabelDecisionMode.ClassProbabilityThreshold;
        for (int i = 0; i < pixels; i++)
        {
            int bestC = 0;
            float best = 0;
            if (classThreshold)
            {
                // 類別機率門檻：只看前景類別自身機率，不必贏過背景。多個前景都過門檻時取較高者。
                for (int c = 1; c < classes; c++)
                {
                    float sv = scoresOk ? scores[c * pixels + i] : map.At(c, i % w, i / w);
                    if (sv >= config.PixelThreshold && sv > best)
                    {
                        best = sv;
                        bestC = c;
                    }
                }
            }
            else
            {
                // argmax：先取含背景在內的最高類別，最高者若是背景或未達像素門檻則維持背景。
                best = classes > 0 && scoresOk ? scores[i] : 0;
                for (int c = 1; c < classes; c++)
                {
                    float sv = scoresOk ? scores[c * pixels + i] : map.At(c, i % w, i / w);
                    if (sv > best)
                    {
                        best = sv;
                        bestC = c;
                    }
                }
                if (!(bestC > 0 && best >= config.PixelThreshold))
                    bestC = 0;
            }

            if (bestC > 0)
            {
                mask[i] = (ushort)bestC;
                score[i] = best;
            }
        }
        // P0-1：連通域前先做形態學開閉運算（預設 None，不改變舊行為）。
        SegmentationPostProcessor.ApplyMorphology(mask, score, map, config);

        var regions = ExtractRegions(mask, score, w, h);
        var kept = new List<PredictedRegion>();
        var filtered = new List<PredictedRegion>();
        var output = new ushort[w * h];

        bool wantGray = config.MinBackgroundGrayDiff > 0;
        bool grayAvailable = wantGray && gray is not null && gray.Length >= w * h;
        // 背景灰階差用的戳記陣列同樣向陣列池租借，離開時歸還。
        stamp = grayAvailable ? System.Buffers.ArrayPool<int>.Shared.Rent(w * h) : null;
        if (stamp is not null) Array.Clear(stamp, 0, w * h);
        int stampId = 0;

        foreach (var region in regions)
        {
            region.AspectRatio = SegmentationPostProcessor.AspectRatio(region);
            var reasons = new List<string>();

            if (region.Score < config.RegionThreshold)
                reasons.Add($"區域平均信心低於區域閾值（{region.Score:0.###} < {config.RegionThreshold:0.###}）"); // 整塊刪除

            var feature = config.FeatureThresholds.FirstOrDefault(f => f.ClassId == region.ClassId && f.Enabled);
            if (feature is not null)
            {
                if (region.Area < feature.MinArea || region.Area > feature.MaxArea)
                    reasons.Add($"不符合類別特徵閾值面積範圍（面積 {region.Area}，允許 {feature.MinArea}～{(feature.MaxArea == int.MaxValue ? "不限" : feature.MaxArea.ToString())}）");
                if (region.LongSide < feature.MinLongSide || region.LongSide > feature.MaxLongSide)
                    reasons.Add($"不符合類別特徵閾值長邊範圍（長邊 {region.LongSide:0.#}）");
                if (region.ShortSide < feature.MinShortSide || region.ShortSide > feature.MaxShortSide)
                    reasons.Add($"不符合類別特徵閾值短邊範圍（短邊 {region.ShortSide:0.#}）");
            }

            // 先檢查不需灰階的條件；已被過濾的區域不再計算背景灰階差（不影響有效區域判定，節省 CPU）。
            var extra = SegmentationPostProcessor.CheckRegionFilters(region, config, false);
            if (grayAvailable && reasons.Count == 0 && extra.Length == 0)
            {
                stampId++;
                region.BackgroundGrayDiff = SegmentationPostProcessor.BackgroundGrayDiff(region, mask, gray!, w, h, stamp!, stampId);
                extra = SegmentationPostProcessor.CheckRegionFilters(region, config, true);
            }
            if (extra.Length > 0)
                reasons.Add(extra);

            if (reasons.Count > 0)
            {
                region.FilterReason = string.Join("；", reasons);
                filtered.Add(region);
                continue;
            }

            kept.Add(region);
            foreach (var idx in region.PixelIndices)
                output[idx] = region.ClassId;
        }

        return new ThresholdApplyResult
        {
            Mask = output,
            Regions = kept,
            FilteredRegions = filtered,
            BackgroundGrayDiffSkipped = wantGray && !grayAvailable
        };
        }
        finally
        {
            // 歸還內部緩衝；回傳的 output 遮罩是新陣列，不受影響。
            System.Buffers.ArrayPool<ushort>.Shared.Return(mask);
            System.Buffers.ArrayPool<float>.Shared.Return(score);
            if (stamp is not null) System.Buffers.ArrayPool<int>.Shared.Return(stamp);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static List<PredictedRegion> ExtractRegions(ushort[] mask, float[] score, int width, int height)
    {
        // 8 連通 flood fill。使用陣列堆疊並以索引加減取得鄰居，避免每個像素做除法／取餘數（Debug 組建下成本高）。
        // 連通定義與掃描順序和舊版相同，因此區域結果完全一致。
        // 造訪旗標只在本次連通域搜尋內使用，改由陣列池租借並清為 false。
        int visitLen = width * height;
        var visited = System.Buffers.ArrayPool<bool>.Shared.Rent(visitLen);
        Array.Clear(visited, 0, visitLen);
        var result = new List<PredictedRegion>();
        var stack = new int[Math.Max(16, Math.Min(mask.Length, 4096))];

        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int start = row + x;
                if (visited[start] || mask[start] == 0)
                    continue;

                ushort cls = mask[start];
                var pixels = new List<int>();
                int sp = 0;
                stack[sp++] = start;
                visited[start] = true;
                int minX = x, minY = y, maxX = x, maxY = y;
                double scoreSum = 0;

                while (sp > 0)
                {
                    int i = stack[--sp];
                    pixels.Add(i);
                    int cy = i / width;
                    int cx = i - cy * width;
                    scoreSum += score[i];
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cx > maxX) maxX = cx;
                    if (cy > maxY) maxY = cy;

                    bool left = cx > 0, right = cx < width - 1, up = cy > 0, down = cy < height - 1;
                    // 與舊版相同的 8 個方向
                    if (right) Push(ref stack, ref sp, visited, mask, cls, i + 1);
                    if (left) Push(ref stack, ref sp, visited, mask, cls, i - 1);
                    if (down) Push(ref stack, ref sp, visited, mask, cls, i + width);
                    if (up) Push(ref stack, ref sp, visited, mask, cls, i - width);
                    if (right && down) Push(ref stack, ref sp, visited, mask, cls, i + width + 1);
                    if (right && up) Push(ref stack, ref sp, visited, mask, cls, i - width + 1);
                    if (left && down) Push(ref stack, ref sp, visited, mask, cls, i + width - 1);
                    if (left && up) Push(ref stack, ref sp, visited, mask, cls, i - width - 1);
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

        System.Buffers.ArrayPool<bool>.Shared.Return(visited);
        return result;
    }

    private static void Push(ref int[] stack, ref int sp, bool[] visited, ushort[] mask, ushort cls, int ni)
    {
        if (visited[ni] || mask[ni] != cls)
            return;
        visited[ni] = true;
        if (sp == stack.Length)
            Array.Resize(ref stack, stack.Length * 2);
        stack[sp++] = ni;
    }
}
