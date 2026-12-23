using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>
/// 測量：找線、找圓、卡尺、凹凸點。每項可有遮罩；異常抑制開啟時單項失敗不阻斷其餘項目。
/// </summary>
public static class MeasurementEngine
{
    public static VisionToolImageResult Run(
        VisionToolDocument document,
        RgbImageBuffer image,
        string imageId,
        VisionToolScriptEngine scripts)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var gray = VisionGeometry.ToGray(image);
        var results = new List<MeasurementItemResult>();
        foreach (var item in document.MeasurementItems.Where(i => i.Enabled))
        {
            MeasurementItemResult result;
            try
            {
                result = MeasureOne(item, gray, image.Width, image.Height);
            }
            catch (Exception ex)
            {
                result = Fail(item, "測量例外：" + ex.Message);
            }

            if (!result.Success && !document.SuppressMeasurementFailures)
            {
                results.Add(result);
                sw.Stop();
                return new VisionToolImageResult
                {
                    ImageId = imageId,
                    NodeId = document.NodeId,
                    TypeId = document.TypeId,
                    Success = false,
                    Measurements = results,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds,
                    Message = $"測量項「{item.Name}」失敗，且未開啟異常抑制：{result.Message}"
                };
            }

            results.Add(result);
        }

        var script = scripts.RunMeasurementJudge(document.MeasurementScriptSource, results);
        sw.Stop();
        bool ok = script.Success;
        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = ok,
            Measurements = results,
            Judgment = script.Success ? script.Text : "NG",
            JudgmentDetail = script.Message,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = ok
                ? $"測量完成：{results.Count} 項，判定 {script.Text}，耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
                : script.Message
        };
    }

    public static MeasurementItemResult MeasureOne(MeasurementItem item, byte[] gray, int width, int height)
    {
        return item.Kind switch
        {
            MeasurementKind.FindLine => FindLine(item, gray, width, height),
            MeasurementKind.FindCircle => FindCircle(item, gray, width, height),
            MeasurementKind.Caliper => Caliper(item, gray, width, height),
            MeasurementKind.Convexity => Convexity(item, gray, width, height),
            _ => Fail(item, "未知測量類型。")
        };
    }

    private static MeasurementItemResult FindLine(MeasurementItem item, byte[] gray, int width, int height)
    {
        var edges = ScanEdges(item, gray, width, height, radial: false);
        if (edges.Count < 4)
            return Fail(item, "找不到足夠的邊緣點。");

        if (!FitLineRansac(edges, out var x1, out var y1, out var x2, out var y2, out var error))
            return Fail(item, "直線擬合失敗。");

        double length = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        double angle = Math.Atan2(y2 - y1, x2 - x1) * 180.0 / Math.PI;
        return Finish(item, length, (x1 + x2) * 0.5, (y1 + y2) * 0.5, x2, y2, 0, angle, error,
            $"找線成功：長度 {length:0.00}，角度 {angle:0.00}°，擬合誤差 {error:0.000}。");
    }

    private static MeasurementItemResult FindCircle(MeasurementItem item, byte[] gray, int width, int height)
    {
        var edges = ScanEdges(item, gray, width, height, radial: true);
        if (edges.Count < 6)
            return Fail(item, "找不到足夠的圓周邊緣點。");

        if (!FitCircleRansac(edges, out var cx, out var cy, out var radius, out var error))
            return Fail(item, "圓擬合失敗。");

        return Finish(item, radius, cx, cy, cx + radius, cy, radius, 0, error,
            $"找圓成功：圓心 ({cx:0.00},{cy:0.00})，半徑 {radius:0.00}，擬合誤差 {error:0.000}。");
    }

    private static MeasurementItemResult Caliper(MeasurementItem item, byte[] gray, int width, int height)
    {
        var roi = item.Roi;
        int samples = Math.Max(8, item.ScanCount);
        var widths = new List<double>();
        var centers = new List<(double X, double Y)>();
        for (int i = 0; i < samples; i++)
        {
            double t = (i + 0.5) / samples;
            double y = roi.Y + t * roi.Height;
            var profile = new List<(double X, double G)>();
            for (double x = roi.X; x <= roi.X + roi.Width; x += 0.5)
            {
                if (Masked(item, x, y))
                    continue;
                profile.Add((x, Sample(gray, width, height, x, y)));
            }

            var peaks = FindEdgePairs(profile, item.Polarity, item.EdgeThreshold);
            if (peaks.Count >= 2)
            {
                double w = Math.Abs(peaks[^1] - peaks[0]);
                widths.Add(w);
                centers.Add(((peaks[0] + peaks[^1]) * 0.5, y));
            }
        }

        if (widths.Count == 0)
            return Fail(item, "卡尺找不到邊緣對。");

        double meanW = widths.Average();
        double cx = centers.Average(c => c.X);
        double cy = centers.Average(c => c.Y);
        return Finish(item, meanW, cx, cy, cx + meanW, cy, 0, 0, Std(widths),
            $"卡尺成功：寬度 {meanW:0.00}，中心 ({cx:0.00},{cy:0.00})。");
    }

    private static MeasurementItemResult Convexity(MeasurementItem item, byte[] gray, int width, int height)
    {
        var mask = new byte[gray.Length];
        var roi = item.Roi;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!roi.Contains(x, y) || Masked(item, x, y))
                    continue;
                mask[y * width + x] = gray[y * width + x] >= item.BinaryThreshold ? (byte)1 : (byte)0;
            }
        }

        var regions = VisionGeometry.MaskToRegions(mask, width, height, gray, "輪廓", ConnectivityKind.Eight);
        var region = regions.OrderByDescending(r => r.Area).FirstOrDefault();
        if (region is null || region.Contour.Count < 3)
            return Fail(item, "凹凸點找不到有效輪廓。");

        var hull = VisionGeometry.ConvexHull(region.Contour);
        double maxDepth = 0;
        VisionPoint defect = region.Contour[0];
        foreach (var p in region.Contour)
        {
            double d = DistanceToHull(p, hull);
            if (d > maxDepth)
            {
                maxDepth = d;
                defect = p;
            }
        }

        return Finish(item, maxDepth, defect.X, defect.Y, region.CentroidX, region.CentroidY, 0, 0, 0,
            $"凹凸點成功：最大缺陷深度 {maxDepth:0.00}，位置 ({defect.X:0.0},{defect.Y:0.0})。");
    }

    private static List<VisionPoint> ScanEdges(MeasurementItem item, byte[] gray, int width, int height, bool radial)
    {
        var roi = item.Roi;
        var edges = new List<VisionPoint>();
        int scans = Math.Max(8, item.ScanCount);
        if (radial)
        {
            double cx = roi.X + roi.Width * 0.5;
            double cy = roi.Y + roi.Height * 0.5;
            double maxR = Math.Max(roi.Width, roi.Height) * 0.5;
            for (int i = 0; i < scans; i++)
            {
                double ang = i * 2 * Math.PI / scans;
                double best = 0;
                VisionPoint bestPt = default;
                double prev = Sample(gray, width, height, cx, cy);
                for (double r = 1; r <= maxR; r += 0.5)
                {
                    double x = cx + Math.Cos(ang) * r;
                    double y = cy + Math.Sin(ang) * r;
                    if (Masked(item, x, y) || !roi.Contains(x, y))
                        continue;
                    double g = Sample(gray, width, height, x, y);
                    double mag = Math.Abs(g - prev);
                    if (AcceptPolarity(g - prev, item.Polarity) && mag > best && mag >= item.EdgeThreshold)
                    {
                        best = mag;
                        bestPt = new VisionPoint(x, y);
                    }

                    prev = g;
                }

                if (best > 0)
                    edges.Add(bestPt);
            }
        }
        else
        {
            bool horizontal = roi.Width >= roi.Height;
            for (int i = 0; i < scans; i++)
            {
                double t = (i + 0.5) / scans;
                double best = 0;
                VisionPoint bestPt = default;
                if (horizontal)
                {
                    double x = roi.X + t * roi.Width;
                    double prev = Sample(gray, width, height, x, roi.Y);
                    for (double y = roi.Y; y <= roi.Y + roi.Height; y += 0.5)
                    {
                        if (Masked(item, x, y))
                            continue;
                        double g = Sample(gray, width, height, x, y);
                        double mag = Math.Abs(g - prev);
                        if (AcceptPolarity(g - prev, item.Polarity) && mag > best && mag >= item.EdgeThreshold)
                        {
                            best = mag;
                            bestPt = new VisionPoint(x, y);
                        }

                        prev = g;
                    }
                }
                else
                {
                    double y = roi.Y + t * roi.Height;
                    double prev = Sample(gray, width, height, roi.X, y);
                    for (double x = roi.X; x <= roi.X + roi.Width; x += 0.5)
                    {
                        if (Masked(item, x, y))
                            continue;
                        double g = Sample(gray, width, height, x, y);
                        double mag = Math.Abs(g - prev);
                        if (AcceptPolarity(g - prev, item.Polarity) && mag > best && mag >= item.EdgeThreshold)
                        {
                            best = mag;
                            bestPt = new VisionPoint(x, y);
                        }

                        prev = g;
                    }
                }

                if (best > 0)
                    edges.Add(bestPt);
            }
        }

        return edges;
    }

    private static bool FitLineRansac(List<VisionPoint> pts, out double x1, out double y1, out double x2, out double y2, out double error)
    {
        x1 = y1 = x2 = y2 = error = 0;
        var rng = new Random(7);
        int bestInliers = 0;
        List<VisionPoint> best = pts;
        for (int iter = 0; iter < 40; iter++)
        {
            var a = pts[rng.Next(pts.Count)];
            var b = pts[rng.Next(pts.Count)];
            if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 1)
                continue;
            var inliers = pts.Where(p => DistanceToLine(p, a, b) < 2.0).ToList();
            if (inliers.Count > bestInliers)
            {
                bestInliers = inliers.Count;
                best = inliers;
            }
        }

        if (best.Count < 2)
            return false;
        LeastSquaresLine(best, out x1, out y1, out x2, out y2);
        var p1 = new VisionPoint(x1, y1);
        var p2 = new VisionPoint(x2, y2);
        error = best.Average(p => DistanceToLine(p, p1, p2));
        return true;
    }

    private static void LeastSquaresLine(List<VisionPoint> pts, out double x1, out double y1, out double x2, out double y2)
    {
        double mx = pts.Average(p => p.X);
        double my = pts.Average(p => p.Y);
        double xx = 0, yy = 0, xy = 0;
        foreach (var p in pts)
        {
            xx += (p.X - mx) * (p.X - mx);
            yy += (p.Y - my) * (p.Y - my);
            xy += (p.X - mx) * (p.Y - my);
        }

        double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        double dx = Math.Cos(angle);
        double dy = Math.Sin(angle);
        double minT = double.MaxValue, maxT = double.MinValue;
        foreach (var p in pts)
        {
            double t = (p.X - mx) * dx + (p.Y - my) * dy;
            minT = Math.Min(minT, t);
            maxT = Math.Max(maxT, t);
        }

        x1 = mx + dx * minT;
        y1 = my + dy * minT;
        x2 = mx + dx * maxT;
        y2 = my + dy * maxT;
    }

    private static bool FitCircleRansac(List<VisionPoint> pts, out double cx, out double cy, out double radius, out double error)
    {
        cx = cy = radius = error = 0;
        var rng = new Random(11);
        int bestInliers = 0;
        List<VisionPoint> best = pts;
        for (int iter = 0; iter < 50; iter++)
        {
            var a = pts[rng.Next(pts.Count)];
            var b = pts[rng.Next(pts.Count)];
            var c = pts[rng.Next(pts.Count)];
            if (!CircleFrom3(a, b, c, out var tcx, out var tcy, out var tr) || tr < 2)
                continue;
            var inliers = pts.Where(p => Math.Abs(Dist(p.X, p.Y, tcx, tcy) - tr) < 2.2).ToList();
            if (inliers.Count > bestInliers)
            {
                bestInliers = inliers.Count;
                best = inliers;
            }
        }

        if (best.Count < 3)
            return false;
        AlgebraicCircle(best, out cx, out cy, out radius);
        double ccx = cx, ccy = cy, rr = radius;
        error = best.Average(p => Math.Abs(Dist(p.X, p.Y, ccx, ccy) - rr));
        return radius > 1;
    }

    private static void AlgebraicCircle(List<VisionPoint> pts, out double cx, out double cy, out double radius)
    {
        // Kasa 代數圓擬合。
        double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, sx3 = 0, sy3 = 0, sxy2 = 0, syx2 = 0;
        int n = pts.Count;
        foreach (var p in pts)
        {
            double x = p.X, y = p.Y;
            sx += x;
            sy += y;
            sxx += x * x;
            syy += y * y;
            sxy += x * y;
            sx3 += x * x * x;
            sy3 += y * y * y;
            sxy2 += x * y * y;
            syx2 += y * x * x;
        }

        double c = n * sxx - sx * sx;
        double d = n * sxy - sx * sy;
        double e = n * (sx3 + sxy2) - (sxx + syy) * sx;
        double g = n * syy - sy * sy;
        double h = n * (sy3 + syx2) - (sxx + syy) * sy;
        double denom = 2 * (c * g - d * d);
        if (Math.Abs(denom) < 1e-9)
        {
            cx = sx / n;
            cy = sy / n;
            radius = pts.Average(p => Dist(p.X, p.Y, sx / n, sy / n));
            return;
        }

        cx = (e * g - d * h) / denom;
        cy = (c * h - d * e) / denom;
        double ccx = cx, ccy = cy;
        radius = pts.Average(p => Dist(p.X, p.Y, ccx, ccy));
    }

    private static bool CircleFrom3(VisionPoint a, VisionPoint b, VisionPoint c, out double cx, out double cy, out double r)
    {
        cx = cy = r = 0;
        double d = 2 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
        if (Math.Abs(d) < 1e-9)
            return false;
        double a2 = a.X * a.X + a.Y * a.Y;
        double b2 = b.X * b.X + b.Y * b.Y;
        double c2 = c.X * c.X + c.Y * c.Y;
        cx = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
        cy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
        r = Dist(a.X, a.Y, cx, cy);
        return true;
    }

    private static List<double> FindEdgePairs(List<(double X, double G)> profile, EdgePolarity polarity, double threshold)
    {
        var xs = new List<double>();
        for (int i = 1; i < profile.Count; i++)
        {
            double d = profile[i].G - profile[i - 1].G;
            if (Math.Abs(d) >= threshold && AcceptPolarity(d, polarity))
                xs.Add(profile[i].X);
        }

        return xs;
    }

    private static bool AcceptPolarity(double delta, EdgePolarity polarity) => polarity switch
    {
        EdgePolarity.DarkToLight => delta > 0,
        EdgePolarity.LightToDark => delta < 0,
        _ => Math.Abs(delta) > 0
    };

    private static bool Masked(MeasurementItem item, double x, double y)
    {
        if (item.MaskPolygon.Count < 3)
            return false;
        if (PointInPolygon(item.MaskPolygon, x, y))
            return true;
        for (int i = 0; i < item.MaskPolygon.Count; i++)
        {
            var a = item.MaskPolygon[i];
            var b = item.MaskPolygon[(i + 1) % item.MaskPolygon.Count];
            if (DistanceToSegment(new VisionPoint(x, y), a, b) <= 0.75)
                return true;
        }

        return false;
    }

    private static bool PointInPolygon(List<VisionPoint> poly, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            if ((poly[i].Y > y) != (poly[j].Y > y) &&
                x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X)
                inside = !inside;
        }

        return inside;
    }

    private static double Sample(byte[] gray, int width, int height, double x, double y)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(y), 0, height - 1);
        int x1 = Math.Min(width - 1, x0 + 1);
        int y1 = Math.Min(height - 1, y0 + 1);
        double tx = x - x0, ty = y - y0;
        double g00 = gray[y0 * width + x0];
        double g10 = gray[y0 * width + x1];
        double g01 = gray[y1 * width + x0];
        double g11 = gray[y1 * width + x1];
        return (1 - tx) * (1 - ty) * g00 + tx * (1 - ty) * g10 + (1 - tx) * ty * g01 + tx * ty * g11;
    }

    private static double DistanceToLine(VisionPoint p, VisionPoint a, VisionPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9)
            return Dist(p.X, p.Y, a.X, a.Y);
        return Math.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
    }

    private static double DistanceToHull(VisionPoint p, List<VisionPoint> hull)
    {
        double best = double.MaxValue;
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            best = Math.Min(best, DistanceToSegment(p, a, b));
        }

        return best == double.MaxValue ? 0 : best;
    }

    private static double DistanceToSegment(VisionPoint p, VisionPoint a, VisionPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-9)
            return Dist(p.X, p.Y, a.X, a.Y);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        return Dist(p.X, p.Y, a.X + t * dx, a.Y + t * dy);
    }

    private static double Dist(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2, dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Std(List<double> values)
    {
        if (values.Count == 0)
            return 0;
        double m = values.Average();
        return Math.Sqrt(values.Average(v => (v - m) * (v - m)));
    }

    private static MeasurementItemResult Finish(
        MeasurementItem item, double value, double x, double y, double x2, double y2,
        double radius, double angle, double error, string message)
    {
        bool within = value >= item.ToleranceMin && value <= item.ToleranceMax;
        return new MeasurementItemResult
        {
            ItemId = item.Id,
            Name = item.Name,
            Kind = item.Kind,
            Success = true,
            WithinTolerance = within,
            Value = value,
            X = x,
            Y = y,
            X2 = x2,
            Y2 = y2,
            Radius = radius,
            AngleDeg = angle,
            FitError = error,
            Message = message + (within ? " 公差內。" : " 超出公差。")
        };
    }

    private static MeasurementItemResult Fail(MeasurementItem item, string message) => new()
    {
        ItemId = item.Id,
        Name = item.Name,
        Kind = item.Kind,
        Success = false,
        WithinTolerance = false,
        Message = message
    };
}
