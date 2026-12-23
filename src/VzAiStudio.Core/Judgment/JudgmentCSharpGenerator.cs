using System.Globalization;
using System.Text;

namespace VzAiStudio.Core.Judgment;

/// <summary>把條件 UI 轉成可編譯執行的 C# 腳本。</summary>
public static class JudgmentCSharpGenerator
{
    public static string Generate(JudgmentDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JudgmentEvaluator.EnsureDefaults(document);

        var sb = new StringBuilder();
        sb.AppendLine("// 由條件 UI 自動產生的 C# 綜合判定腳本。可再手動修改。");
        sb.AppendLine("public static string IntegrationClassifier(JudgmentSample sample)");
        sb.AppendLine("{");

        foreach (var cls in document.Classes.Where(c => !c.IsFallback).OrderBy(c => c.Priority))
        {
            if (cls.Conditions.Count == 0)
                continue;
            sb.Append("    if (");
            sb.Append(GenerateClassExpression(cls));
            sb.AppendLine(")");
            sb.AppendLine($"        return {Quote(cls.Name)};");
        }

        var fallback = document.Classes.FirstOrDefault(c => c.IsFallback)?.Name ?? "OK";
        sb.AppendLine($"    return {Quote(fallback)};");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateClassExpression(JudgmentClassRule cls)
    {
        var parts = cls.Conditions.Select(GenerateConditionExpression).ToList();
        if (parts.Count == 0)
            return "false";
        string join = cls.BetweenConditions == JudgmentLogic.Or ? " || " : " && ";
        return "(" + string.Join(join, parts) + ")";
    }

    private static string GenerateConditionExpression(JudgmentCondition condition)
    {
        var module = Quote(string.IsNullOrWhiteSpace(condition.ModuleNodeId) ? condition.ModuleDisplayName : condition.ModuleNodeId);
        var sb = new StringBuilder();
        sb.Append("JudgmentScriptApi.MatchModule(sample, ");
        sb.Append(module);
        sb.Append(", ");
        sb.Append(Quote(condition.ClassName ?? ""));
        sb.Append(", ");
        sb.Append(condition.IsNegated ? "true" : "false");
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Area));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.LongSide));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.ShortSide));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Count));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Angle));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Score));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Gray));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Contrast));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.RelativeGray));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.Roundness));
        sb.Append(", ");
        sb.Append(condition.PositionEnabled ? "true" : "false");
        sb.Append(", ");
        sb.Append(PolygonLiteral(condition.PositionRegions));
        sb.Append(", ");
        sb.Append(condition.ClusterEnabled ? "true" : "false");
        sb.Append(", ");
        sb.Append(CircleLiteral(condition.ClusterCircle));
        sb.Append(", ");
        sb.Append(RangeLiteral(condition.ClusterCount));
        sb.Append(", ");
        sb.Append(Quote(condition.ModuleDisplayName ?? ""));
        sb.Append(')');
        return sb.ToString();
    }

    private static string RangeLiteral(JudgmentNumericRange range)
    {
        return $"new JudgmentNumericRange {{ Enabled = {(range.Enabled ? "true" : "false")}, Op = JudgmentCompareOp.{range.Op}, Min = {Num(range.Min)}, Max = {Num(range.Max)} }}";
    }

    private static string PolygonLiteral(List<JudgmentRegionShape> shapes)
    {
        if (shapes.Count == 0)
            return "System.Array.Empty<JudgmentRegionShape>()";
        var items = shapes.Select(s =>
        {
            var pts = string.Join(", ", s.Points.Select(p => $"new JudgmentPoint({Num(p.X)}, {Num(p.Y)})"));
            return $"new JudgmentRegionShape {{ IsTwoPointCircle = {(s.IsTwoPointCircle ? "true" : "false")}, CircleX1 = {Num(s.CircleX1)}, CircleY1 = {Num(s.CircleY1)}, CircleX2 = {Num(s.CircleX2)}, CircleY2 = {Num(s.CircleY2)}, Points = new System.Collections.Generic.List<JudgmentPoint> {{ {pts} }} }}";
        });
        return "new JudgmentRegionShape[] { " + string.Join(", ", items) + " }";
    }

    private static string CircleLiteral(JudgmentRegionShape? circle)
    {
        if (circle is null)
            return "null";
        return $"new JudgmentRegionShape {{ IsTwoPointCircle = true, CircleX1 = {Num(circle.CircleX1)}, CircleY1 = {Num(circle.CircleY1)}, CircleX2 = {Num(circle.CircleX2)}, CircleY2 = {Num(circle.CircleY2)} }}";
    }

    private static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Quote(string value) => "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
