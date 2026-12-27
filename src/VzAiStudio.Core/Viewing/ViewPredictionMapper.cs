using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 把視圖座標系的像素級推理結果（分割機率圖、非監督分割得分圖、單通道類別遮罩）映回原圖座標系。
/// 反變換與 ViewImageCropper 的裁切定義完全一致，透過 ViewAffineTransform2D 逆矩陣支援任意旋轉角。
/// 不在任何視圖內的原圖像素視為背景（分割：類別 0 機率 1；非監督：得分 0；遮罩：0）。
/// </summary>
public static class ViewPredictionMapper
{
    /// <summary>建立視圖與原圖之間的雙向 2D 仿射變換矩陣。</summary>
    public static ViewAffineTransform2D BuildTransform(ViewItem view) => ViewAffineTransform2D.FromView(view);

    /// <summary>把原圖像素索引換算成視圖像素索引（與 ViewImageCropper 像素中心定義一致）。</summary>
    public static (double Vx, double Vy) MapOriginalToView(ViewItem view, double ox, double oy)
    {
        var tf = ViewAffineTransform2D.FromView(view);
        var pt = tf.OriginalToView(ox, oy);
        return (pt.X, pt.Y);
    }

    private static bool TryGetBilinearParams(
        in ViewAffineTransform2D tf,
        int mapWidth,
        int mapHeight,
        int ox,
        int oy,
        out int x0,
        out int y0,
        out int x1,
        out int y1,
        out double w00,
        out double w10,
        out double w01,
        out double w11)
    {
        x0 = y0 = x1 = y1 = 0;
        w00 = w10 = w01 = w11 = 0;

        double vx = tf.Inv11 * ox + tf.Inv12 * oy + tf.InvTx;
        double vy = tf.Inv21 * ox + tf.Inv22 * oy + tf.InvTy;

        if (vx < -0.5 || vy < -0.5 || vx > mapWidth - 0.5 || vy > mapHeight - 0.5)
            return false;

        double clampedX = Math.Clamp(vx, 0.0, mapWidth - 1);
        double clampedY = Math.Clamp(vy, 0.0, mapHeight - 1);
        x0 = (int)Math.Floor(clampedX);
        y0 = (int)Math.Floor(clampedY);
        x1 = Math.Min(x0 + 1, mapWidth - 1);
        y1 = Math.Min(y0 + 1, mapHeight - 1);
        double fx = clampedX - x0;
        double fy = clampedY - y0;
        w00 = (1.0 - fx) * (1.0 - fy);
        w10 = fx * (1.0 - fy);
        w01 = (1.0 - fx) * fy;
        w11 = fx * fy;
        return true;
    }

    /// <summary>合併多個視圖的分割機率圖並以雙線性插值精準映回原圖尺寸。</summary>
    public static ProbabilityMap MapProbabilityMapsToOriginal(
        IReadOnlyList<(ViewItem View, ProbabilityMap Map)> views,
        int originalWidth,
        int originalHeight)
    {
        int classes = Math.Max(1, views.Select(v => v.Map.NumClasses).DefaultIfEmpty(1).Max());
        var merged = new ProbabilityMap
        {
            Width = originalWidth,
            Height = originalHeight,
            NumClasses = classes,
            Scores = new float[classes * originalWidth * originalHeight],
            ElapsedMs = views.Sum(v => v.Map.ElapsedMs)
        };
        int plane = originalWidth * originalHeight;
        for (int i = 0; i < plane; i++)
            merged.Scores[i] = 1f; // 背景

        var sampled = new float[classes];

        foreach (var (view, map) in views)
        {
            if (map.Width <= 0 || map.Height <= 0 || map.Scores.Length < map.NumClasses * map.Width * map.Height)
                continue;

            var tf = ViewAffineTransform2D.FromView(view);
            int mapPlane = map.Width * map.Height;

            for (int oy = 0; oy < originalHeight; oy++)
            {
                int dstRow = oy * originalWidth;
                for (int ox = 0; ox < originalWidth; ox++)
                {
                    if (!TryGetBilinearParams(in tf, map.Width, map.Height, ox, oy,
                            out int x0, out int y0, out int x1, out int y1,
                            out double w00, out double w10, out double w01, out double w11))
                        continue;

                    int i00 = y0 * map.Width + x0;
                    int i10 = y0 * map.Width + x1;
                    int i01 = y1 * map.Width + x0;
                    int i11 = y1 * map.Width + x1;

                    float srcFg = 0f;
                    for (int c = 0; c < classes; c++)
                    {
                        if (c < map.NumClasses)
                        {
                            int cOff = c * mapPlane;
                            float val = (float)(
                                map.Scores[cOff + i00] * w00 +
                                map.Scores[cOff + i10] * w10 +
                                map.Scores[cOff + i01] * w01 +
                                map.Scores[cOff + i11] * w11);
                            sampled[c] = val;
                            if (c > 0 && val > srcFg)
                                srcFg = val;
                        }
                        else
                        {
                            sampled[c] = 0f;
                        }
                    }

                    int dst = dstRow + ox;
                    float dstFg = 0f;
                    for (int c = 1; c < classes; c++)
                        dstFg = Math.Max(dstFg, merged.Scores[c * plane + dst]);

                    bool dstIsBackground = merged.Scores[dst] >= 1f && dstFg <= 0f;
                    if (!dstIsBackground && srcFg < dstFg)
                        continue;

                    for (int c = 0; c < classes; c++)
                        merged.Scores[c * plane + dst] = sampled[c];
                }
            }
        }

        return merged;
    }

    /// <summary>合併多個視圖的非監督分割得分圖並以雙線性插值映回原圖尺寸。</summary>
    public static UnsupervisedScoreCache MapScoreCachesToOriginal(
        IReadOnlyList<(ViewItem View, UnsupervisedScoreCache Cache)> views,
        string imageId,
        int originalWidth,
        int originalHeight)
    {
        var merged = new UnsupervisedScoreCache
        {
            ImageId = imageId,
            Width = originalWidth,
            Height = originalHeight,
            Scores = new float[originalWidth * originalHeight],
            ImageScore = views.Select(v => v.Cache.ImageScore).DefaultIfEmpty(0).Max(),
            ElapsedMs = views.Sum(v => v.Cache.ElapsedMs)
        };

        foreach (var (view, cache) in views)
        {
            if (cache.Width <= 0 || cache.Height <= 0 || cache.Scores.Length < cache.Width * cache.Height)
                continue;

            var tf = ViewAffineTransform2D.FromView(view);
            for (int oy = 0; oy < originalHeight; oy++)
            {
                int dstRow = oy * originalWidth;
                for (int ox = 0; ox < originalWidth; ox++)
                {
                    if (!TryGetBilinearParams(in tf, cache.Width, cache.Height, ox, oy,
                            out int x0, out int y0, out int x1, out int y1,
                            out double w00, out double w10, out double w01, out double w11))
                        continue;

                    float val = (float)(
                        cache.Scores[y0 * cache.Width + x0] * w00 +
                        cache.Scores[y0 * cache.Width + x1] * w10 +
                        cache.Scores[y1 * cache.Width + x0] * w01 +
                        cache.Scores[y1 * cache.Width + x1] * w11);

                    int dst = dstRow + ox;
                    merged.Scores[dst] = Math.Max(merged.Scores[dst], val);
                }
            }
        }

        return merged;
    }

    /// <summary>合併多個視圖的單通道類別遮罩（byte[]）並反投影回原圖座標系。</summary>
    public static byte[] MapMasksToOriginal(
        IReadOnlyList<(ViewItem View, byte[] Mask, int Width, int Height)> views,
        int originalWidth,
        int originalHeight)
    {
        var merged = new byte[Math.Max(0, originalWidth * originalHeight)];
        foreach (var (view, mask, width, height) in views)
        {
            if (width <= 0 || height <= 0 || mask.Length < width * height)
                continue;

            var tf = ViewAffineTransform2D.FromView(view);
            for (int oy = 0; oy < originalHeight; oy++)
            {
                double baseVx = tf.Inv12 * oy + tf.InvTx;
                double baseVy = tf.Inv22 * oy + tf.InvTy;
                int dstRow = oy * originalWidth;
                for (int ox = 0; ox < originalWidth; ox++)
                {
                    int sx = (int)Math.Round(baseVx + tf.Inv11 * ox);
                    int sy = (int)Math.Round(baseVy + tf.Inv21 * ox);
                    if ((uint)sx >= (uint)width || (uint)sy >= (uint)height)
                        continue;
                    byte label = mask[sy * width + sx];
                    if (label != 0)
                        merged[dstRow + ox] = label;
                }
            }
        }

        return merged;
    }
}
