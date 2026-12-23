namespace VzAiStudio.Core.Location;

/// <summary>2D Umeyama／Kabsch 相似變換：旋轉＋均勻縮放＋平移。</summary>
public static class SimilarityTransform2D
{
    public readonly record struct Result(double Scale, double AngleDeg, double Tx, double Ty, double Rmse);

    public static Result Estimate(IReadOnlyList<(double X, double Y)> source, IReadOnlyList<(double X, double Y)> target)
    {
        if (source.Count != target.Count || source.Count < 2)
            throw new ArgumentException("相似變換至少需要兩對對應點。");

        int n = source.Count;
        double sx = 0, sy = 0, tx = 0, ty = 0;
        for (int i = 0; i < n; i++)
        {
            sx += source[i].X;
            sy += source[i].Y;
            tx += target[i].X;
            ty += target[i].Y;
        }

        sx /= n; sy /= n; tx /= n; ty /= n;
        double sxx = 0, sxy = 0, syx = 0, syy = 0, varSrc = 0;
        for (int i = 0; i < n; i++)
        {
            double x = source[i].X - sx, y = source[i].Y - sy;
            double u = target[i].X - tx, v = target[i].Y - ty;
            sxx += u * x;
            sxy += u * y;
            syx += v * x;
            syy += v * y;
            varSrc += x * x + y * y;
        }

        // 2D Kabsch：旋轉角由交叉共變異數決定。
        double angle = Math.Atan2(syx - sxy, sxx + syy);
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double scale = varSrc <= 1e-12 ? 1 : ((sxx + syy) * cos + (syx - sxy) * sin) / varSrc;
        if (scale <= 1e-9)
            scale = 1;

        double ox = tx - scale * (cos * sx - sin * sy);
        double oy = ty - scale * (sin * sx + cos * sy);
        double err = 0;
        for (int i = 0; i < n; i++)
        {
            double px = scale * (cos * source[i].X - sin * source[i].Y) + ox;
            double py = scale * (sin * source[i].X + cos * source[i].Y) + oy;
            double dx = px - target[i].X, dy = py - target[i].Y;
            err += dx * dx + dy * dy;
        }

        return new Result(scale, angle * 180.0 / Math.PI, ox, oy, Math.Sqrt(err / n));
    }

    public static (double X, double Y) Apply(Result t, double x, double y)
    {
        double rad = t.AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        return (t.Scale * (cos * x - sin * y) + t.Tx, t.Scale * (sin * x + cos * y) + t.Ty);
    }
}
