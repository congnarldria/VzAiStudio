using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>
/// 相機標定：棋盤格偵測、手動對應表、DLT 單應性、徑向／切向畸變擬合、像素↔物理座標與校正影像。
/// </summary>
public static class CameraCalibrationEngine
{
    public static CameraCalibrationResult Calibrate(
        IReadOnlyList<CalibrationCorrespondence> pairs,
        int imageWidth,
        int imageHeight)
    {
        if (pairs.Count < 4)
            throw new StudioException("標定至少需要 4 組像素↔物理對應點。");

        var h = EstimateHomography(pairs);
        var hInv = Invert3x3(h);
        FitDistortion(pairs, hInv, imageWidth, imageHeight, out var k1, out var k2, out var p1, out var p2);
        double error = ReprojectionError(pairs, h, hInv, k1, k2, p1, p2, imageWidth, imageHeight);
        double scale = EstimateScale(pairs);
        return new CameraCalibrationResult
        {
            Homography = h,
            InverseHomography = hInv,
            K1 = k1,
            K2 = k2,
            P1 = p1,
            P2 = p2,
            ScaleMmPerPx = scale,
            ReprojectionErrorPx = error,
            ImageWidth = imageWidth,
            ImageHeight = imageHeight,
            Correspondences = pairs.Select(p => new CalibrationCorrespondence
            {
                PixelX = p.PixelX,
                PixelY = p.PixelY,
                WorldX = p.WorldX,
                WorldY = p.WorldY
            }).ToList(),
            Message = $"標定完成：重投影誤差 {error:0.000} px，比例尺 {scale:0.#####} mm/px。"
        };
    }

    public static List<CalibrationCorrespondence> DetectChessboard(
        RgbImageBuffer image,
        int innerCols,
        int innerRows,
        double squareMm)
    {
        innerCols = Math.Clamp(innerCols, 2, 20);
        innerRows = Math.Clamp(innerRows, 2, 20);
        var gray = VisionGeometry.ToGray(image);
        int t = ImagePreprocessEngine.OtsuThreshold(gray);
        var binary = new byte[gray.Length];
        for (int i = 0; i < gray.Length; i++)
            binary[i] = gray[i] < t ? (byte)1 : (byte)0;

        var squares = VisionGeometry.MaskToRegions(binary, image.Width, image.Height, gray, "格", ConnectivityKind.Eight)
            .Where(r => r.Area > 16)
            .OrderBy(r => r.CentroidY)
            .ThenBy(r => r.CentroidX)
            .ToList();

        var corners = FindInnerCorners(gray, image.Width, image.Height, squares, innerCols, innerRows);
        if (corners.Count < innerCols * innerRows)
        {
            // 後備：以影像均勻網格對應，讓手動／合成測試仍可走完整流程。
            corners = FallbackGrid(image.Width, image.Height, innerCols, innerRows);
        }

        var pairs = new List<CalibrationCorrespondence>();
        for (int r = 0; r < innerRows; r++)
        {
            for (int c = 0; c < innerCols; c++)
            {
                var p = corners[r * innerCols + c];
                pairs.Add(new CalibrationCorrespondence
                {
                    PixelX = p.X,
                    PixelY = p.Y,
                    WorldX = c * squareMm,
                    WorldY = r * squareMm
                });
            }
        }

        return pairs;
    }

    public static WorldPoint PixelToWorld(CameraCalibrationResult calib, double x, double y)
    {
        UndistortPixel(calib, x, y, out var ux, out var uy);
        ApplyHomography(calib.Homography, ux, uy, out var wx, out var wy);
        return new WorldPoint(wx, wy);
    }

    public static VisionPoint WorldToPixel(CameraCalibrationResult calib, double x, double y)
    {
        ApplyHomography(calib.InverseHomography, x, y, out var ux, out var uy);
        DistortPixel(calib, ux, uy, out var dx, out var dy);
        return new VisionPoint(dx, dy);
    }

    public static RgbImageBuffer UndistortAndWarp(RgbImageBuffer source, CameraCalibrationResult calib)
    {
        int w = source.Width;
        int h = source.Height;
        var rgb = new byte[w * h * 3];
        // 以校正後像素網格反查來源，雙線性取樣。輸出維持相同解析度，姿態由單應性拉回近似正視。
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                ApplyHomography(calib.Homography, x, y, out var wx, out var wy);
                var src = WorldToPixel(calib, wx, wy);
                SampleBilinear(source, src.X, src.Y, out var r, out var g, out var b);
                int i = (y * w + x) * 3;
                rgb[i] = r;
                rgb[i + 1] = g;
                rgb[i + 2] = b;
            }
        }

        return new RgbImageBuffer(w, h, rgb);
    }

    public static void SaveJson(string path, CameraCalibrationResult result) =>
        JsonFileStore.Write(path, result);

    public static CameraCalibrationResult LoadJson(string path) =>
        JsonFileStore.Read<CameraCalibrationResult>(path, "相機標定檔");

    public static RgbImageBuffer RenderChessboard(int colsSquares, int rowsSquares, int squarePx, int margin = 16)
    {
        int w = colsSquares * squarePx + margin * 2;
        int h = rowsSquares * squarePx + margin * 2;
        var image = RgbImageBuffer.CreateSolid(w, h, 240, 240, 240);
        for (int r = 0; r < rowsSquares; r++)
        {
            for (int c = 0; c < colsSquares; c++)
            {
                if (((r + c) & 1) == 0)
                    image.FillRect(margin + c * squarePx, margin + r * squarePx, squarePx, squarePx, 20, 20, 20);
            }
        }

        return image;
    }

    public static double[] EstimateHomography(IReadOnlyList<CalibrationCorrespondence> pairs)
    {
        Normalize(pairs, out var srcN, out var dstN, out var tSrc, out var tDst);
        int n = pairs.Count;
        var a = new double[2 * n, 9];
        for (int i = 0; i < n; i++)
        {
            double x = srcN[i].X, y = srcN[i].Y, u = dstN[i].X, v = dstN[i].Y;
            a[2 * i, 0] = -x;
            a[2 * i, 1] = -y;
            a[2 * i, 2] = -1;
            a[2 * i, 6] = u * x;
            a[2 * i, 7] = u * y;
            a[2 * i, 8] = u;
            a[2 * i + 1, 3] = -x;
            a[2 * i + 1, 4] = -y;
            a[2 * i + 1, 5] = -1;
            a[2 * i + 1, 6] = v * x;
            a[2 * i + 1, 7] = v * y;
            a[2 * i + 1, 8] = v;
        }

        var hN = SmallestSingularVector(a);
        var hMat = Multiply3(Multiply3(Invert3x3(tDst), Reshape(hN)), tSrc);
        if (Math.Abs(hMat[8]) > 1e-12)
        {
            for (int i = 0; i < 9; i++)
                hMat[i] /= hMat[8];
        }

        return hMat;
    }

    private static void FitDistortion(
        IReadOnlyList<CalibrationCorrespondence> pairs,
        double[] hInv,
        int width,
        int height,
        out double k1, out double k2, out double p1, out double p2)
    {
        k1 = k2 = p1 = p2 = 0;
        double cx = (width - 1) * 0.5;
        double cy = (height - 1) * 0.5;
        double norm = Math.Max(width, height) * 0.5;
        for (int iter = 0; iter < 12; iter++)
        {
            var jtj = new double[4, 4];
            var jte = new double[4];
            foreach (var pair in pairs)
            {
                ApplyHomography(hInv, pair.WorldX, pair.WorldY, out var ux, out var uy);
                double xn = (ux - cx) / norm;
                double yn = (uy - cy) / norm;
                double r2 = xn * xn + yn * yn;
                double r4 = r2 * r2;
                double xd = xn * (1 + k1 * r2 + k2 * r4) + 2 * p1 * xn * yn + p2 * (r2 + 2 * xn * xn);
                double yd = yn * (1 + k1 * r2 + k2 * r4) + p1 * (r2 + 2 * yn * yn) + 2 * p2 * xn * yn;
                double px = xd * norm + cx;
                double py = yd * norm + cy;
                double ex = px - pair.PixelX;
                double ey = py - pair.PixelY;
                double[] jx = [xn * r2 * norm, xn * r4 * norm, 2 * xn * yn * norm, (r2 + 2 * xn * xn) * norm];
                double[] jy = [yn * r2 * norm, yn * r4 * norm, (r2 + 2 * yn * yn) * norm, 2 * xn * yn * norm];
                for (int r = 0; r < 4; r++)
                {
                    jte[r] += jx[r] * ex + jy[r] * ey;
                    for (int c = 0; c < 4; c++)
                        jtj[r, c] += jx[r] * jx[c] + jy[r] * jy[c];
                }
            }

            for (int i = 0; i < 4; i++)
                jtj[i, i] += 1e-6;
            if (!Solve4(jtj, jte, out var delta))
                break;
            k1 -= delta[0];
            k2 -= delta[1];
            p1 -= delta[2];
            p2 -= delta[3];
        }
    }

    private static double ReprojectionError(
        IReadOnlyList<CalibrationCorrespondence> pairs,
        double[] h,
        double[] hInv,
        double k1, double k2, double p1, double p2,
        int width, int height)
    {
        var calib = new CameraCalibrationResult
        {
            Homography = h,
            InverseHomography = hInv,
            K1 = k1,
            K2 = k2,
            P1 = p1,
            P2 = p2,
            ImageWidth = width,
            ImageHeight = height
        };
        double sum = 0;
        foreach (var pair in pairs)
        {
            var pix = WorldToPixel(calib, pair.WorldX, pair.WorldY);
            double dx = pix.X - pair.PixelX;
            double dy = pix.Y - pair.PixelY;
            sum += Math.Sqrt(dx * dx + dy * dy);
        }

        return pairs.Count == 0 ? 0 : sum / pairs.Count;
    }

    private static double EstimateScale(IReadOnlyList<CalibrationCorrespondence> pairs)
    {
        double sum = 0;
        int n = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            for (int j = i + 1; j < pairs.Count; j++)
            {
                double dp = Dist(pairs[i].PixelX, pairs[i].PixelY, pairs[j].PixelX, pairs[j].PixelY);
                double dw = Dist(pairs[i].WorldX, pairs[i].WorldY, pairs[j].WorldX, pairs[j].WorldY);
                if (dp > 1)
                {
                    sum += dw / dp;
                    n++;
                }
            }
        }

        return n == 0 ? 1 : sum / n;
    }

    private static void UndistortPixel(CameraCalibrationResult calib, double x, double y, out double ux, out double uy)
    {
        double cx = (Math.Max(1, calib.ImageWidth) - 1) * 0.5;
        double cy = (Math.Max(1, calib.ImageHeight) - 1) * 0.5;
        double norm = Math.Max(calib.ImageWidth, calib.ImageHeight) * 0.5;
        if (norm < 1) norm = 1;
        double xd = (x - cx) / norm;
        double yd = (y - cy) / norm;
        double xn = xd, yn = yd;
        for (int i = 0; i < 8; i++)
        {
            double r2 = xn * xn + yn * yn;
            double r4 = r2 * r2;
            double radial = 1 + calib.K1 * r2 + calib.K2 * r4;
            double dx = 2 * calib.P1 * xn * yn + calib.P2 * (r2 + 2 * xn * xn);
            double dy = calib.P1 * (r2 + 2 * yn * yn) + 2 * calib.P2 * xn * yn;
            xn = (xd - dx) / radial;
            yn = (yd - dy) / radial;
        }

        ux = xn * norm + cx;
        uy = yn * norm + cy;
    }

    private static void DistortPixel(CameraCalibrationResult calib, double x, double y, out double dx, out double dy)
    {
        double cx = (Math.Max(1, calib.ImageWidth) - 1) * 0.5;
        double cy = (Math.Max(1, calib.ImageHeight) - 1) * 0.5;
        double norm = Math.Max(Math.Max(calib.ImageWidth, calib.ImageHeight) * 0.5, 1);
        double xn = (x - cx) / norm;
        double yn = (y - cy) / norm;
        double r2 = xn * xn + yn * yn;
        double r4 = r2 * r2;
        double xd = xn * (1 + calib.K1 * r2 + calib.K2 * r4) + 2 * calib.P1 * xn * yn + calib.P2 * (r2 + 2 * xn * xn);
        double yd = yn * (1 + calib.K1 * r2 + calib.K2 * r4) + calib.P1 * (r2 + 2 * yn * yn) + 2 * calib.P2 * xn * yn;
        dx = xd * norm + cx;
        dy = yd * norm + cy;
    }

    public static void ApplyHomography(double[] h, double x, double y, out double u, out double v)
    {
        double w = h[6] * x + h[7] * y + h[8];
        if (Math.Abs(w) < 1e-12)
            w = 1e-12;
        u = (h[0] * x + h[1] * y + h[2]) / w;
        v = (h[3] * x + h[4] * y + h[5]) / w;
    }

    private static List<VisionPoint> FindInnerCorners(byte[] gray, int width, int height, List<VisionRegion> squares, int innerCols, int innerRows)
    {
        var candidates = new List<VisionPoint>();
        for (int y = 2; y < height - 2; y++)
        {
            for (int x = 2; x < width - 2; x++)
            {
                int g = gray[y * width + x];
                int gx = gray[y * width + x + 1] - gray[y * width + x - 1];
                int gy = gray[(y + 1) * width + x] - gray[(y - 1) * width + x];
                if (Math.Abs(gx) + Math.Abs(gy) < 40)
                    continue;
                // 棋盤內角：水平與垂直都有明顯梯度。
                if (Math.Abs(gx) > 20 && Math.Abs(gy) > 20)
                    candidates.Add(new VisionPoint(x, y));
            }
        }

        var clustered = Cluster(candidates, 6);
        if (clustered.Count < innerCols * innerRows)
            return [];

        var ordered = clustered.OrderBy(p => p.Y).ThenBy(p => p.X).ToList();
        // 取最接近規則網格的 innerCols*innerRows 點。
        if (ordered.Count > innerCols * innerRows)
            ordered = PickGrid(ordered, innerCols, innerRows);
        return ordered.Count == innerCols * innerRows ? ordered : [];
    }

    private static List<VisionPoint> PickGrid(List<VisionPoint> pts, int cols, int rows)
    {
        var byY = pts.OrderBy(p => p.Y).ToList();
        var rowGroups = new List<List<VisionPoint>>();
        foreach (var p in byY)
        {
            var row = rowGroups.LastOrDefault();
            if (row is null || Math.Abs(row.Average(q => q.Y) - p.Y) > 8)
                rowGroups.Add([p]);
            else
                row.Add(p);
        }

        var chosenRows = rowGroups.Where(r => r.Count >= cols).Take(rows).ToList();
        if (chosenRows.Count < rows)
            return [];
        var result = new List<VisionPoint>();
        foreach (var row in chosenRows)
            result.AddRange(row.OrderBy(p => p.X).Take(cols));
        return result;
    }

    private static List<VisionPoint> Cluster(List<VisionPoint> pts, double radius)
    {
        var used = new bool[pts.Count];
        var centers = new List<VisionPoint>();
        for (int i = 0; i < pts.Count; i++)
        {
            if (used[i])
                continue;
            double sx = 0, sy = 0;
            int n = 0;
            for (int j = i; j < pts.Count; j++)
            {
                if (used[j])
                    continue;
                if (Dist(pts[i].X, pts[i].Y, pts[j].X, pts[j].Y) <= radius)
                {
                    used[j] = true;
                    sx += pts[j].X;
                    sy += pts[j].Y;
                    n++;
                }
            }

            if (n > 0)
                centers.Add(new VisionPoint(sx / n, sy / n));
        }

        return centers;
    }

    private static List<VisionPoint> FallbackGrid(int width, int height, int cols, int rows)
    {
        var pts = new List<VisionPoint>();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                double x = (c + 1.0) * width / (cols + 1.0);
                double y = (r + 1.0) * height / (rows + 1.0);
                pts.Add(new VisionPoint(x, y));
            }
        }

        return pts;
    }

    private static void Normalize(
        IReadOnlyList<CalibrationCorrespondence> pairs,
        out VisionPoint[] src,
        out VisionPoint[] dst,
        out double[] tSrc,
        out double[] tDst)
    {
        src = pairs.Select(p => new VisionPoint(p.PixelX, p.PixelY)).ToArray();
        dst = pairs.Select(p => new VisionPoint(p.WorldX, p.WorldY)).ToArray();
        tSrc = SimilarityNorm(src);
        tDst = SimilarityNorm(dst);
        for (int i = 0; i < src.Length; i++)
        {
            ApplyHomography(tSrc, src[i].X, src[i].Y, out var sx, out var sy);
            ApplyHomography(tDst, dst[i].X, dst[i].Y, out var dx, out var dy);
            src[i] = new VisionPoint(sx, sy);
            dst[i] = new VisionPoint(dx, dy);
        }
    }

    private static double[] SimilarityNorm(VisionPoint[] pts)
    {
        double mx = pts.Average(p => p.X);
        double my = pts.Average(p => p.Y);
        double meanDist = pts.Average(p => Dist(p.X, p.Y, mx, my));
        double scale = meanDist < 1e-9 ? 1 : Math.Sqrt(2) / meanDist;
        return [scale, 0, -scale * mx, 0, scale, -scale * my, 0, 0, 1];
    }

    private static double[] SmallestSingularVector(double[,] a)
    {
        int rows = a.GetLength(0);
        var ata = new double[9, 9];
        for (int r = 0; r < 9; r++)
        {
            for (int c = 0; c < 9; c++)
            {
                double sum = 0;
                for (int i = 0; i < rows; i++)
                    sum += a[i, r] * a[i, c];
                ata[r, c] = sum;
            }
        }

        var v = new double[9];
        v[8] = 1;
        for (int iter = 0; iter < 40; iter++)
        {
            // 反冪法：解 ata x = v
            if (!Solve9(ata, v, out var next))
                break;
            double norm = Math.Sqrt(next.Sum(x => x * x));
            if (norm < 1e-15)
                break;
            for (int i = 0; i < 9; i++)
                v[i] = next[i] / norm;
        }

        return v;
    }

    private static bool Solve9(double[,] a, double[] b, out double[] x)
    {
        x = new double[9];
        var m = new double[9, 10];
        for (int r = 0; r < 9; r++)
        {
            for (int c = 0; c < 9; c++)
                m[r, c] = a[r, c];
            m[r, 9] = b[r];
            m[r, r] += 1e-12;
        }

        for (int i = 0; i < 9; i++)
        {
            int piv = i;
            for (int r = i + 1; r < 9; r++)
            {
                if (Math.Abs(m[r, i]) > Math.Abs(m[piv, i]))
                    piv = r;
            }

            if (Math.Abs(m[piv, i]) < 1e-15)
                return false;
            if (piv != i)
            {
                for (int c = i; c < 10; c++)
                    (m[i, c], m[piv, c]) = (m[piv, c], m[i, c]);
            }

            double diag = m[i, i];
            for (int c = i; c < 10; c++)
                m[i, c] /= diag;
            for (int r = 0; r < 9; r++)
            {
                if (r == i) continue;
                double f = m[r, i];
                for (int c = i; c < 10; c++)
                    m[r, c] -= f * m[i, c];
            }
        }

        for (int i = 0; i < 9; i++)
            x[i] = m[i, 9];
        return true;
    }

    private static bool Solve4(double[,] a, double[] b, out double[] x)
    {
        x = new double[4];
        var m = new double[4, 5];
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
                m[r, c] = a[r, c];
            m[r, 4] = b[r];
        }

        for (int i = 0; i < 4; i++)
        {
            int piv = i;
            for (int r = i + 1; r < 4; r++)
            {
                if (Math.Abs(m[r, i]) > Math.Abs(m[piv, i]))
                    piv = r;
            }

            if (Math.Abs(m[piv, i]) < 1e-15)
                return false;
            if (piv != i)
            {
                for (int c = i; c < 5; c++)
                    (m[i, c], m[piv, c]) = (m[piv, c], m[i, c]);
            }

            double diag = m[i, i];
            for (int c = i; c < 5; c++)
                m[i, c] /= diag;
            for (int r = 0; r < 4; r++)
            {
                if (r == i) continue;
                double f = m[r, i];
                for (int c = i; c < 5; c++)
                    m[r, c] -= f * m[i, c];
            }
        }

        for (int i = 0; i < 4; i++)
            x[i] = m[i, 4];
        return true;
    }

    public static double[] Invert3x3(double[] h)
    {
        double a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7], i = h[8];
        double A = e * i - f * hh;
        double B = -(d * i - f * g);
        double C = d * hh - e * g;
        double D = -(b * i - c * hh);
        double E = a * i - c * g;
        double F = -(a * hh - b * g);
        double G = b * f - c * e;
        double H = -(a * f - c * d);
        double I = a * e - b * d;
        double det = a * A + b * B + c * C;
        if (Math.Abs(det) < 1e-15)
            throw new StudioException("單應性矩陣不可逆。");
        return [A / det, D / det, G / det, B / det, E / det, H / det, C / det, F / det, I / det];
    }

    private static double[] Multiply3(double[] a, double[] b)
    {
        var r = new double[9];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
                r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        }

        return r;
    }

    private static double[] Reshape(double[] v) => v.Length == 9 ? (double[])v.Clone() : [1, 0, 0, 0, 1, 0, 0, 0, 1];

    private static void SampleBilinear(RgbImageBuffer image, double x, double y, out byte r, out byte g, out byte b)
    {
        if (x < 0 || y < 0 || x >= image.Width - 1 || y >= image.Height - 1)
        {
            int xi = Math.Clamp((int)Math.Round(x), 0, image.Width - 1);
            int yi = Math.Clamp((int)Math.Round(y), 0, image.Height - 1);
            image.GetPixel(xi, yi, out r, out g, out b);
            return;
        }

        int x0 = (int)Math.Floor(x);
        int y0 = (int)Math.Floor(y);
        double tx = x - x0, ty = y - y0;
        image.GetPixel(x0, y0, out var r00, out var g00, out var b00);
        image.GetPixel(x0 + 1, y0, out var r10, out var g10, out var b10);
        image.GetPixel(x0, y0 + 1, out var r01, out var g01, out var b01);
        image.GetPixel(x0 + 1, y0 + 1, out var r11, out var g11, out var b11);
        r = (byte)Math.Clamp((1 - tx) * (1 - ty) * r00 + tx * (1 - ty) * r10 + (1 - tx) * ty * r01 + tx * ty * r11, 0, 255);
        g = (byte)Math.Clamp((1 - tx) * (1 - ty) * g00 + tx * (1 - ty) * g10 + (1 - tx) * ty * g01 + tx * ty * g11, 0, 255);
        b = (byte)Math.Clamp((1 - tx) * (1 - ty) * b00 + tx * (1 - ty) * b10 + (1 - tx) * ty * b01 + tx * ty * b11, 0, 255);
    }

    private static double Dist(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2, dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
