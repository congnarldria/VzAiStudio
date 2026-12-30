using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>
/// P0-1 監督分割連通域後處理：形態學開閉運算、面積／平均信心／長寬比／周圍背景灰階差過濾。
/// 所有新參數預設為「不啟用／不限」，因此舊專案與舊行為完全不變。
/// 被過濾的區域不會消失，會如實記錄在 <see cref="ThresholdApplyResult.FilteredRegions"/> 並附繁體中文原因。
/// </summary>
public static class SegmentationPostProcessor
{
    /// <summary>周圍背景環的外擴半徑（像素）。</summary>
    public const int BackgroundRingRadius = 3;

    /// <summary>是否啟用任何形態學運算。</summary>
    public static bool MorphologyEnabled(SegmentationInferConfig config) =>
        config.MorphologyOperation != SegmentationMorphologyOperation.None && config.MorphologyRadius > 0;

    /// <summary>是否啟用任何 P0-1 新增的區域過濾條件。</summary>
    public static bool RegionFilterEnabled(SegmentationInferConfig config) =>
        config.MinArea > 0 || config.MaxArea > 0 || config.MinMeanConfidence > 0 ||
        config.MinAspectRatio > 0 || config.MaxAspectRatio > 0 || config.MinBackgroundGrayDiff > 0;

    /// <summary>
    /// 在像素閾值產生的類別遮罩上，逐類別套用形態學開／閉運算（就地修改）。
    /// 開運算＝先腐蝕再膨脹（去除孤立雜點）；閉運算＝先膨脹再腐蝕（補齊細縫）。
    /// 膨脹只寫入背景像素，不會覆蓋其他類別；新補上的像素信心取該類別機率圖的值。
    /// 結構元素採方形（半徑 r 即 (2r+1)×(2r+1)），以可分離的最大／最小濾波實作，確保 CPU 上夠快。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ApplyMorphology(ushort[] mask, float[] score, ProbabilityMap map, SegmentationInferConfig config)
    {
        if (!MorphologyEnabled(config))
            return;

        int w = map.Width;
        int h = map.Height;
        int r = Math.Clamp(config.MorphologyRadius, 1, 64);
        int n = w * h;

        // 找出實際出現的前景類別。
        var classes = new SortedSet<ushort>();
        for (int i = 0; i < n; i++)
            if (mask[i] != 0)
                classes.Add(mask[i]);
        if (classes.Count == 0)
            return;

        // 原始遮罩副本只在本次形態學運算內使用，改由陣列池租借，避免每次複製都配置大型陣列。
        var original = System.Buffers.ArrayPool<ushort>.Shared.Rent(n);
        Array.Copy(mask, original, n);
        try
        {
        var src = MorphBuffer(ref t_src, n);
        var tmp = MorphBuffer(ref t_tmp, n);
        var tmp2 = MorphBuffer(ref t_tmp2, n);

        foreach (var cls in classes)
        {
            var fgIdx = MorphIndexList();
            fgIdx.Clear();
            for (int i = 0; i < n; i++)
            {
                bool on = original[i] == cls;
                src[i] = (byte)(on ? 1 : 0);
                if (on) fgIdx.Add(i);
            }

            byte[] result = config.MorphologyOperation switch
            {
                SegmentationMorphologyOperation.Open => Dilate(Erode(src, tmp, w, h, r), tmp2, w, h, r),
                SegmentationMorphologyOperation.Close => Erode(Dilate(src, tmp, w, h, r), tmp2, w, h, r),
                SegmentationMorphologyOperation.OpenThenClose => Close(Open(src, tmp, tmp2, w, h, r), tmp, tmp2, w, h, r),
                SegmentationMorphologyOperation.CloseThenOpen => Open(Close(src, tmp, tmp2, w, h, r), tmp, tmp2, w, h, r),
                _ => src
            };

            // 開運算只會移除原前景像素；閉運算新增的像素必在原前景外擴 reach 範圍內。只檢查候選像素，結果與全圖掃描相同。
            bool openOnly = config.MorphologyOperation == SegmentationMorphologyOperation.Open;
            int reach = r * (config.MorphologyOperation is SegmentationMorphologyOperation.OpenThenClose or SegmentationMorphologyOperation.CloseThenOpen ? 2 : 1);
            var cand = MorphCandidateList();
            cand.Clear();
            if (openOnly)
            {
                cand.AddRange(fgIdx);
            }
            else
            {
                var stamp = MorphStamp(n);
                stampGen++;
                if (stampGen == int.MaxValue) { Array.Clear(stamp, 0, stamp.Length); stampGen = 1; }
                int gen = stampGen;
                foreach (int f in fgIdx)
                {
                    int fy = f / w, fx = f - fy * w;
                    int y0 = Math.Max(0, fy - reach), y1 = Math.Min(h - 1, fy + reach);
                    int x0 = Math.Max(0, fx - reach), x1 = Math.Min(w - 1, fx + reach);
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        int rr = yy * w;
                        for (int xx = x0; xx <= x1; xx++)
                        {
                            int ci = rr + xx;
                            if (stamp[ci] == gen) continue;
                            stamp[ci] = gen;
                            cand.Add(ci);
                        }
                    }
                }
            }

            foreach (int i in cand)
            {
                bool before = src[i] != 0;
                bool after = result[i] != 0;
                if (before == after)
                    continue;
                if (before && !after)
                {
                    // 被開運算移除：只有目前仍是本類別時才清成背景。
                    if (mask[i] == cls)
                    {
                        mask[i] = 0;
                        score[i] = 0;
                    }
                }
                else if (original[i] == 0 && mask[i] == 0)
                {
                    // 被閉運算補上的背景像素。
                    mask[i] = cls;
                    score[i] = cls < map.NumClasses ? map.Scores[cls * n + i] : 0f;
                }
                else if (original[i] == 0 && mask[i] != 0 && mask[i] != cls && cls < map.NumClasses)
                {
                    // 兩個類別同時補到同一背景像素時，取機率較高者。
                    float p = map.Scores[cls * n + i];
                    if (p > score[i])
                    {
                        mask[i] = cls;
                        score[i] = p;
                    }
                }
            }
        }
        }
        finally
        {
            System.Buffers.ArrayPool<ushort>.Shared.Return(original);
        }
    }

    // 開運算＝先腐蝕再膨脹；閉運算＝先膨脹再腐蝕。中間結果另配置，避免緩衝互相覆蓋。
    private static byte[] Open(byte[] src, byte[] a, byte[] b, int w, int h, int r) => Dilate(Erode(src, a, w, h, r), b, w, h, r);

    private static byte[] Close(byte[] src, byte[] a, byte[] b, int w, int h, int r) => Erode(Dilate(src, a, w, h, r), b, w, h, r);

    /// <summary>
    /// 方形膨脹（稀疏實作）：只走訪前景像素並將其 (2r+1)×(2r+1) 鄰域設為前景。
    /// 結果與逐像素定義相同；缺陷通常只佔少量像素，因此比全圖掃描快。影像外忽略。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] Dilate(byte[] src, byte[] dst, int w, int h, int r)
    {
        Array.Clear(dst, 0, w * h);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (src[row + x] == 0)
                    continue;
                int y0 = Math.Max(0, y - r), y1 = Math.Min(h - 1, y + r);
                int x0 = Math.Max(0, x - r), x1 = Math.Min(w - 1, x + r);
                for (int yy = y0; yy <= y1; yy++)
                {
                    int rr = yy * w;
                    for (int xx = x0; xx <= x1; xx++)
                        dst[rr + xx] = 1;
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// 方形腐蝕（稀疏實作）：只有前景像素可能保留，逐一檢查其 (2r+1)×(2r+1) 鄰域是否全為前景。
    /// 影像外視為背景，因此靠近邊界 r 像素內的前景會被腐蝕掉。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] Erode(byte[] src, byte[] dst, int w, int h, int r)
    {
        Array.Clear(dst, 0, w * h);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (src[row + x] == 0)
                    continue;
                if (x - r < 0 || x + r >= w || y - r < 0 || y + r >= h)
                    continue;
                bool all = true;
                for (int yy = y - r; yy <= y + r && all; yy++)
                {
                    int rr = yy * w;
                    for (int xx = x - r; xx <= x + r; xx++)
                    {
                        if (src[rr + xx] == 0)
                        {
                            all = false;
                            break;
                        }
                    }
                }
                if (all)
                    dst[row + x] = 1;
            }
        }
        return dst;
    }

    /// <summary>長寬比＝外接框長邊／短邊（≥ 1）。</summary>
    public static double AspectRatio(PredictedRegion region) =>
        region.ShortSide <= 0 ? 1 : region.LongSide / region.ShortSide;

    /// <summary>
    /// 計算連通域與周圍背景環（外擴 <see cref="BackgroundRingRadius"/> 像素、排除所有前景像素）的平均灰階差絕對值。
    /// 若環內沒有可用背景像素則回傳 -1（表示無法計算，不過濾）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static double BackgroundGrayDiff(PredictedRegion region, ushort[] foregroundMask, byte[] gray, int w, int h, int[] stamp, int stampId)
    {
        double regionSum = 0;
        foreach (var idx in region.PixelIndices)
        {
            stamp[idx] = stampId;
            regionSum += gray[idx];
        }

        double regionMean = region.PixelIndices.Count == 0 ? 0 : regionSum / region.PixelIndices.Count;
        int r = BackgroundRingRadius;
        int x0 = Math.Max(0, region.MinX - r), x1 = Math.Min(w - 1, region.MaxX + r);
        int y0 = Math.Max(0, region.MinY - r), y1 = Math.Min(h - 1, region.MaxY + r);
        double bgSum = 0;
        int bgCount = 0;
        int ringStamp = -stampId;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int i = y * w + x;
                if (foregroundMask[i] != 0 || stamp[i] == ringStamp)
                    continue;

                // 以方形（Chebyshev）距離判斷是否落在外擴環內：需與本區域任一像素距離 ≤ r。
                bool near = false;
                int ny0 = Math.Max(0, y - r), ny1 = Math.Min(h - 1, y + r);
                int nx0 = Math.Max(0, x - r), nx1 = Math.Min(w - 1, x + r);
                for (int yy = ny0; yy <= ny1 && !near; yy++)
                    for (int xx = nx0; xx <= nx1; xx++)
                        if (stamp[yy * w + xx] == stampId)
                        {
                            near = true;
                            break;
                        }

                if (!near)
                    continue;
                stamp[i] = ringStamp;
                bgSum += gray[i];
                bgCount++;
            }
        }

        region.MeanGray = regionMean;
        if (bgCount == 0)
            return -1;
        return Math.Abs(regionMean - bgSum / bgCount);
    }

    /// <summary>
    /// 檢查 P0-1 新增過濾條件，回傳繁體中文原因（空字串表示通過）。
    /// </summary>
    public static string CheckRegionFilters(PredictedRegion region, SegmentationInferConfig config, bool grayAvailable)
    {
        var reasons = new List<string>();
        if (config.MinArea > 0 && region.Area < config.MinArea)
            reasons.Add($"面積小於下限（面積 {region.Area} < {config.MinArea}）");
        if (config.MaxArea > 0 && region.Area > config.MaxArea)
            reasons.Add($"面積大於上限（面積 {region.Area} > {config.MaxArea}）");
        if (config.MinMeanConfidence > 0 && region.Score < config.MinMeanConfidence)
            reasons.Add($"平均信心不足（平均信心 {region.Score:0.###} < {config.MinMeanConfidence:0.###}）");
        double aspect = region.AspectRatio;
        if (config.MinAspectRatio > 0 && aspect < config.MinAspectRatio)
            reasons.Add($"長寬比小於下限（長寬比 {aspect:0.##} < {config.MinAspectRatio:0.##}）");
        if (config.MaxAspectRatio > 0 && aspect > config.MaxAspectRatio)
            reasons.Add($"長寬比大於上限（長寬比 {aspect:0.##} > {config.MaxAspectRatio:0.##}）");
        if (config.MinBackgroundGrayDiff > 0 && grayAvailable && region.BackgroundGrayDiff >= 0 &&
            region.BackgroundGrayDiff < config.MinBackgroundGrayDiff)
            reasons.Add($"背景灰階差不足（灰階差 {region.BackgroundGrayDiff:0.##} < {config.MinBackgroundGrayDiff:0.##}）");
        return string.Join("；", reasons);
    }

    /// <summary>
    /// 嘗試讀取專案內某張影像並轉成灰階（0.299R＋0.587G＋0.114B）。
    /// 找不到影像、格式不支援或尺寸與機率圖不符時回傳 null（呼叫端略過背景灰階差，不崩潰）。
    /// imageId 可為原圖識別碼，或視圖樣本識別碼（影像__視圖）。
    /// </summary>
#if !VZ_SHARED_RUNTIME // 以下只在工作站使用，產線 SDK 不編入
    public static byte[]? TryLoadGray(string projectRoot, string imageId, int width, int height)
    {
        try
        {
            var catalogPath = Path.Combine(projectRoot, StudioFormat.ImagesFolderName, StudioFormat.ImageCatalogFileName);
            if (!File.Exists(catalogPath))
                return null;
            var catalog = JsonFileStore.Read<ImageCatalogDocument>(catalogPath, "影像清單");
            var image = catalog.Images.FirstOrDefault(i => i.Id == imageId)
                        ?? catalog.Images.FirstOrDefault(i => imageId.StartsWith(i.Id + "__", StringComparison.Ordinal));
            if (image is null)
                return null;
            var path = ProjectService.ResolveImagePath(projectRoot, image);
            if (!File.Exists(path))
                return null;
            var decoded = StudioImageCodec.DecodeFile(path);
            if (decoded.Width != width || decoded.Height != height)
                return null; // 視圖裁切或縮放後尺寸不同，無法逐像素對應，誠實略過。
            return ToGray(decoded.Rgb, width, height);
        }
        catch
        {
            return null;
        }
    }

#endif
    /// <summary>RGB 交錯緩衝轉灰階。</summary>
    public static byte[] ToGray(byte[] rgb, int width, int height)
    {
        var gray = new byte[width * height];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 3;
            gray[i] = (byte)Math.Clamp((int)Math.Round(0.299 * rgb[p] + 0.587 * rgb[p + 1] + 0.114 * rgb[p + 2]), 0, 255);
        }

        return gray;
    }
[ThreadStatic] private static byte[]? t_src;
    [ThreadStatic] private static byte[]? t_tmp;
    [ThreadStatic] private static byte[]? t_tmp2;
    [ThreadStatic] private static int[]? t_stamp;
    [ThreadStatic] private static int stampGen;

    [ThreadStatic] private static List<int>? t_fg;
    [ThreadStatic] private static List<int>? t_cand;
    private static List<int> MorphIndexList() => t_fg ??= new List<int>();
    private static List<int> MorphCandidateList() => t_cand ??= new List<int>();

    private static byte[] MorphBuffer(ref byte[]? buf, int n)
    {
        if (buf is null || buf.Length < n) buf = new byte[n];
        return buf;
    }

    private static int[] MorphStamp(int n)
    {
        if (t_stamp is null || t_stamp.Length < n) t_stamp = new int[n];
        return t_stamp;
    }
}
