namespace VzAiStudio.Core.GeometricMatching;

/// <summary>
/// 純 C# 傳統邊緣方向餘弦匹配。無 LibTorch、無顯卡也可完整執行。
/// 正式路徑優先呼叫原生 vz_geom_match_find；本引擎作為無 DLL 時的完整後備。
/// </summary>
public static class GeometricMatchEngine
{
    public static List<GeometricMatchHit> Find(
        byte[] image,
        int width,
        int height,
        int channels,
        IReadOnlyList<GeometricMatchTemplate> templates,
        GeometricMatchConfig config,
        byte[]? searchMask = null,
        CancellationToken cancellationToken = default)
    {
        config.Clamp();
        if (templates.Count == 0)
            return [];
        var search = ToGray(image, width, height, channels);
        // 與原生 vz_geom_match_find 相同：先在金字塔頂層粗搜，再回到原解析度做鄰域精搜與次像素修正。
        // 舊後備路徑以約 1/12 模板短邊為步長、只在 ±2 px 內修正，週期性螺牙容易鎖到錯誤峰值。
        var pyramid = BuildPyramid(search, width, height, levels: 3);
        int top = pyramid.Count - 1;
        var topLevel = pyramid[top];
        var coarseField = Sobel(topLevel.Pixels, topLevel.Width, topLevel.Height);
        double scaleLv = topLevel.Width / (double)Math.Max(1, width);
        var fineField = Sobel(search, width, height);
        ApplyMask(fineField, searchMask, width, height);

        int roiX = Math.Clamp(config.RoiW > 0 ? config.RoiX : 0, 0, Math.Max(0, width - 1));
        int roiY = Math.Clamp(config.RoiH > 0 ? config.RoiY : 0, 0, Math.Max(0, height - 1));
        int roiW = config.RoiW > 0 ? config.RoiW : width;
        int roiH = config.RoiH > 0 ? config.RoiH : height;
        roiW = Math.Clamp(roiW, 1, width - roiX);
        roiH = Math.Clamp(roiH, 1, height - roiY);

        var hits = new List<GeometricMatchHit>();
        foreach (var templ in templates)
        {
            var edges = BuildEdges(templ);
            if (edges.Count < 8)
                continue;

            int step = Math.Max(1, (int)Math.Round(Math.Min(templ.Width, templ.Height) * scaleLv / 6.0));
            var coarse = new List<GeometricMatchHit>();
            for (double ang = config.AngleMinDeg; ang <= config.AngleMaxDeg + 1e-6; ang += config.AngleStepDeg)
            for (double sc = config.ScaleMin; sc <= config.ScaleMax + 1e-6; sc += config.ScaleStep)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double tw = templ.Width * sc * scaleLv;
                double th = templ.Height * sc * scaleLv;
                int x0 = (int)(roiX * scaleLv + tw * 0.5);
                int y0 = (int)(roiY * scaleLv + th * 0.5);
                int x1 = (int)((roiX + roiW) * scaleLv - tw * 0.5);
                int y1 = (int)((roiY + roiH) * scaleLv - th * 0.5);
                x0 = Math.Clamp(x0, 0, topLevel.Width - 1);
                y0 = Math.Clamp(y0, 0, topLevel.Height - 1);
                x1 = Math.Clamp(x1, 0, topLevel.Width - 1);
                y1 = Math.Clamp(y1, 0, topLevel.Height - 1);
                for (int y = y0; y <= y1; y += step)
                for (int x = x0; x <= x1; x += step)
                {
                    float score = ScoreAt(coarseField, topLevel.Width, topLevel.Height, edges, templ, x, y, ang, sc * scaleLv);
                    if (score < config.MinScore * 0.75)
                        continue;
                    coarse.Add(new GeometricMatchHit
                    {
                        ClassId = templ.ClassId,
                        X = x / Math.Max(1e-6, scaleLv),
                        Y = y / Math.Max(1e-6, scaleLv),
                        AngleDeg = ang,
                        Scale = sc,
                        Score = score
                    });
                }
            }

            coarse.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (coarse.Count > 40)
                coarse.RemoveRange(40, coarse.Count - 40);

            int rad = Math.Max(2, step * (1 << top));
            double angStep = Math.Max(0.5, config.AngleStepDeg * 0.5);
            double scStep = Math.Max(0.01, config.ScaleStep * 0.5);
            foreach (var cand in coarse)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var best = new GeometricMatchHit
                {
                    ClassId = cand.ClassId,
                    X = cand.X,
                    Y = cand.Y,
                    AngleDeg = cand.AngleDeg,
                    Scale = cand.Scale,
                    Score = -1
                };
                for (double ang = cand.AngleDeg - config.AngleStepDeg; ang <= cand.AngleDeg + config.AngleStepDeg + 1e-6; ang += angStep)
                {
                    if (ang < config.AngleMinDeg - 1e-6 || ang > config.AngleMaxDeg + 1e-6)
                        continue;
                    for (double sc = cand.Scale - config.ScaleStep; sc <= cand.Scale + config.ScaleStep + 1e-6; sc += scStep)
                    {
                        if (sc < config.ScaleMin - 1e-6 || sc > config.ScaleMax + 1e-6)
                            continue;
                        for (int dy = -rad; dy <= rad; dy++)
                        for (int dx = -rad; dx <= rad; dx++)
                        {
                            double x = cand.X + dx;
                            double y = cand.Y + dy;
                            float score = ScoreAt(fineField, width, height, edges, templ, x, y, ang, sc);
                            if (score > best.Score)
                            {
                                best.X = x;
                                best.Y = y;
                                best.AngleDeg = ang;
                                best.Scale = sc;
                                best.Score = score;
                            }
                        }
                    }
                }

                if (best.Score < config.MinScore)
                    continue;
                RefineSubpixel(fineField, width, height, edges, templ, best);
                best.X = Math.Clamp(best.X, 0, width);
                best.Y = Math.Clamp(best.Y, 0, height);
                hits.Add(best);
            }
        }

        return Nms(hits, templates, config);
    }

    public static GeometricMatchTemplate CropTemplate(
        byte[] image, int width, int height, int channels,
        byte classId, string name, string color,
        double x, double y, double w, double h)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(y), 0, height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(x + w), x0 + 1, width);
        int y1 = Math.Clamp((int)Math.Ceiling(y + h), y0 + 1, height);
        int tw = x1 - x0, th = y1 - y0;
        var gray = ToGray(image, width, height, channels);
        var crop = new byte[tw * th];
        for (int yy = 0; yy < th; yy++)
            Buffer.BlockCopy(gray, (y0 + yy) * width + x0, crop, yy * tw, tw);
        return new GeometricMatchTemplate
        {
            ClassId = classId,
            Name = name,
            Color = color,
            Width = tw,
            Height = th,
            Channels = 1,
            Image = crop,
            Mask = new byte[tw * th],
            SourceX = x0,
            SourceY = y0,
            SourceWidth = tw,
            SourceHeight = th
        };
    }

    private static List<(float X, float Y, float Dx, float Dy)> BuildEdges(GeometricMatchTemplate templ)
    {
        var field = Sobel(templ.Image, templ.Width, templ.Height);
        ApplyMask(field, templ.Mask, templ.Width, templ.Height);
        float cx = (templ.Width - 1) * 0.5f, cy = (templ.Height - 1) * 0.5f;
        var edges = new List<(float, float, float, float)>();
        float sum = 0; int n = 0;
        foreach (var m in field.Mag)
        {
            if (m > 1) { sum += m; n++; }
        }

        float thresh = n == 0 ? 8 : Math.Max(8, sum / n * 0.45f);
        for (int y = 1; y < templ.Height - 1; y++)
        for (int x = 1; x < templ.Width - 1; x++)
        {
            int i = y * templ.Width + x;
            if (field.Mag[i] < thresh)
                continue;
            float inv = 1f / Math.Max(1e-6f, field.Mag[i]);
            edges.Add((x - cx, y - cy, field.Gx[i] * inv, field.Gy[i] * inv));
        }

        return edges;
    }

    private static float ScoreAt(
        GradField field, int width, int height,
        List<(float X, float Y, float Dx, float Dy)> edges,
        GeometricMatchTemplate templ,
        double cx, double cy, double angleDeg, double scale)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cs = Math.Cos(rad), sn = Math.Sin(rad);
        double acc = 0;
        foreach (var e in edges)
        {
            double rx = (e.X * cs - e.Y * sn) * scale;
            double ry = (e.X * sn + e.Y * cs) * scale;
            double rdx = e.Dx * cs - e.Dy * sn;
            double rdy = e.Dx * sn + e.Dy * cs;
            int ix = (int)Math.Round(cx + rx);
            int iy = (int)Math.Round(cy + ry);
            if (ix < 0 || iy < 0 || ix >= width || iy >= height)
                continue;
            int i = iy * width + ix;
            float mag = field.Mag[i];
            if (mag < 4)
                continue;
            acc += (rdx * field.Gx[i] + rdy * field.Gy[i]) / mag;
        }

        return edges.Count == 0 ? 0 : (float)(acc / edges.Count);
    }

    /// <summary>在整數峰值四周做拋物線次像素修正，讓定位對齊不必被整數格點拖偏。</summary>
    private static void RefineSubpixel(
        GradField field, int width, int height,
        List<(float X, float Y, float Dx, float Dy)> edges,
        GeometricMatchTemplate templ,
        GeometricMatchHit hit)
    {
        float Score(double x, double y) => ScoreAt(field, width, height, edges, templ, x, y, hit.AngleDeg, hit.Scale);
        float cx = Score(hit.X, hit.Y);
        float xm = Score(hit.X - 1, hit.Y);
        float xp = Score(hit.X + 1, hit.Y);
        float ym = Score(hit.X, hit.Y - 1);
        float yp = Score(hit.X, hit.Y + 1);
        double nx = hit.X + ParabolaOffset(xm, cx, xp);
        double ny = hit.Y + ParabolaOffset(ym, cx, yp);
        float refined = Score(nx, ny);
        // 次像素取樣仍走最近鄰，分數變差時保留整數峰值，避免 NMS 改選錯誤角度。
        if (refined + 1e-6f >= hit.Score)
        {
            hit.X = nx;
            hit.Y = ny;
            hit.Score = refined;
        }
    }

    private static double ParabolaOffset(float left, float center, float right)
    {
        double denom = left - 2.0 * center + right;
        if (Math.Abs(denom) < 1e-9)
            return 0;
        return Math.Clamp(0.5 * (left - right) / denom, -0.75, 0.75);
    }

    private static List<(byte[] Pixels, int Width, int Height)> BuildPyramid(byte[] src, int width, int height, int levels)
    {
        var pyramid = new List<(byte[] Pixels, int Width, int Height)> { (src, width, height) };
        for (int lv = 1; lv < levels; lv++)
        {
            var prev = pyramid[^1];
            if (prev.Width < 16 || prev.Height < 16)
                break;
            pyramid.Add(Downsample(prev.Pixels, prev.Width, prev.Height));
        }
        return pyramid;
    }

    private static (byte[] Pixels, int Width, int Height) Downsample(byte[] src, int width, int height)
    {
        int dw = Math.Max(1, width / 2);
        int dh = Math.Max(1, height / 2);
        var dst = new byte[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            int y0 = Math.Min(height - 1, y * 2);
            int y1 = Math.Min(height - 1, y0 + 1);
            for (int x = 0; x < dw; x++)
            {
                int x0 = Math.Min(width - 1, x * 2);
                int x1 = Math.Min(width - 1, x0 + 1);
                int sum = src[y0 * width + x0] + src[y0 * width + x1] + src[y1 * width + x0] + src[y1 * width + x1];
                dst[y * dw + x] = (byte)(sum / 4);
            }
        }
        return (dst, dw, dh);
    }

    private static List<GeometricMatchHit> Nms(List<GeometricMatchHit> hits, IReadOnlyList<GeometricMatchTemplate> templates, GeometricMatchConfig config)
    {
        var size = templates.ToDictionary(t => t.ClassId, t => t);
        var ordered = hits.OrderByDescending(h => h.Score).ToList();
        var kept = new List<GeometricMatchHit>();
        foreach (var h in ordered)
        {
            bool overlap = false;
            foreach (var k in kept)
            {
                if (k.ClassId != h.ClassId)
                    continue;
                if (Iou(k, h, size) >= config.NmsIou)
                {
                    overlap = true;
                    break;
                }
            }

            if (!overlap)
                kept.Add(h);
            if (kept.Count >= config.MaxOutputs)
                break;
        }

        return kept;
    }

    private static double Iou(GeometricMatchHit a, GeometricMatchHit b, Dictionary<byte, GeometricMatchTemplate> size)
    {
        size.TryGetValue(a.ClassId, out var ta);
        size.TryGetValue(b.ClassId, out var tb);
        double aw = (ta?.Width ?? 16) * a.Scale, ah = (ta?.Height ?? 16) * a.Scale;
        double bw = (tb?.Width ?? 16) * b.Scale, bh = (tb?.Height ?? 16) * b.Scale;
        double ax0 = a.X - aw / 2, ay0 = a.Y - ah / 2, ax1 = a.X + aw / 2, ay1 = a.Y + ah / 2;
        double bx0 = b.X - bw / 2, by0 = b.Y - bh / 2, bx1 = b.X + bw / 2, by1 = b.Y + bh / 2;
        double iw = Math.Max(0, Math.Min(ax1, bx1) - Math.Max(ax0, bx0));
        double ih = Math.Max(0, Math.Min(ay1, by1) - Math.Max(ay0, by0));
        double inter = iw * ih;
        double uni = aw * ah + bw * bh - inter;
        return uni <= 1e-6 ? 0 : inter / uni;
    }

    private static byte[] ToGray(byte[] image, int width, int height, int channels)
    {
        if (channels == 1)
            return image;
        var g = new byte[width * height];
        for (int i = 0; i < width * height; i++)
            g[i] = (byte)((image[i * 3] * 77 + image[i * 3 + 1] * 150 + image[i * 3 + 2] * 29) >> 8);
        return g;
    }

    private sealed class GradField
    {
        public float[] Gx = [];
        public float[] Gy = [];
        public float[] Mag = [];
    }

    private static GradField Sobel(byte[] img, int width, int height)
    {
        var f = new GradField { Gx = new float[width * height], Gy = new float[width * height], Mag = new float[width * height] };
        float At(int x, int y)
        {
            x = Math.Clamp(x, 0, width - 1);
            y = Math.Clamp(y, 0, height - 1);
            return img[y * width + x];
        }

        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            float gx = -At(x - 1, y - 1) + At(x + 1, y - 1) - 2 * At(x - 1, y) + 2 * At(x + 1, y) - At(x - 1, y + 1) + At(x + 1, y + 1);
            float gy = -At(x - 1, y - 1) - 2 * At(x, y - 1) - At(x + 1, y - 1) + At(x - 1, y + 1) + 2 * At(x, y + 1) + At(x + 1, y + 1);
            int i = y * width + x;
            f.Gx[i] = gx; f.Gy[i] = gy; f.Mag[i] = MathF.Sqrt(gx * gx + gy * gy);
        }

        return f;
    }

    private static void ApplyMask(GradField field, byte[]? mask, int width, int height)
    {
        if (mask is null || mask.Length < width * height)
            return;
        for (int i = 0; i < width * height; i++)
        {
            if (mask[i] == 0)
                continue;
            field.Gx[i] = 0; field.Gy[i] = 0; field.Mag[i] = 0;
        }
    }
}
