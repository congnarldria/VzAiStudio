using VzAiStudio.Core.Location;

namespace VzAiStudio.Core.AssemblyCheck;

/// <summary>布局規則：各區各類數量全部符合才 OK。</summary>
public static class LayoutTemplateEngine
{
    public static LayoutCheckResult Check(LayoutTemplate layout, IReadOnlyList<LocationPoint> points)
    {
        var result = new LayoutCheckResult { Ok = true };
        foreach (var region in layout.Regions)
        {
            double x0 = region.Cx - region.Width * 0.5;
            double y0 = region.Cy - region.Height * 0.5;
            double x1 = region.Cx + region.Width * 0.5;
            double y1 = region.Cy + region.Height * 0.5;
            foreach (var exp in region.Expectations)
            {
                int actual = points.Count(p =>
                    p.ClassId == exp.ClassId &&
                    p.X >= x0 && p.X <= x1 &&
                    p.Y >= y0 && p.Y <= y1);
                if (actual != exp.ExpectedCount)
                {
                    result.Ok = false;
                    result.Mismatches.Add(new LayoutMismatch
                    {
                        RegionName = region.Name,
                        ClassId = exp.ClassId,
                        Expected = exp.ExpectedCount,
                        Actual = actual
                    });
                }
            }
        }

        result.Summary = result.Ok
            ? "True（OK）：全部布局區數量符合。"
            : "False（NG）：" + string.Join("；", result.Mismatches.Select(m =>
                $"{m.RegionName} 類別{m.ClassId} 期望 {m.Expected} 實際 {m.Actual}"));
        return result;
    }
}
