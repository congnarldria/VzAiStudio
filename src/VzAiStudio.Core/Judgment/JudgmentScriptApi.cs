namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 提供給 C# 判定腳本呼叫的輔助 API。產生器與使用者腳本共用同一套比對邏輯。
/// </summary>
public static class JudgmentScriptApi
{
    public static bool MatchModule(
        JudgmentSample sample,
        string moduleId,
        string className,
        bool negate,
        JudgmentNumericRange area,
        JudgmentNumericRange longSide,
        JudgmentNumericRange shortSide,
        JudgmentNumericRange count,
        JudgmentNumericRange angle,
        JudgmentNumericRange score,
        JudgmentNumericRange gray,
        JudgmentNumericRange contrast,
        JudgmentNumericRange relativeGray,
        JudgmentNumericRange roundness,
        bool positionEnabled,
        JudgmentRegionShape[]? positionRegions,
        bool clusterEnabled,
        JudgmentRegionShape? clusterCircle,
        JudgmentNumericRange clusterCount,
        string? moduleDisplayName = null)
    {
        var document = new JudgmentDocument();
        var condition = new JudgmentCondition
        {
            ModuleNodeId = moduleId,
            ModuleDisplayName = string.IsNullOrWhiteSpace(moduleDisplayName) ? moduleId : moduleDisplayName,
            ClassName = className ?? "",
            NegateModule = negate,
            Existence = negate ? JudgmentExistence.NotExists : JudgmentExistence.Exists,
            Area = area ?? new JudgmentNumericRange(),
            LongSide = longSide ?? new JudgmentNumericRange(),
            ShortSide = shortSide ?? new JudgmentNumericRange(),
            Count = count ?? new JudgmentNumericRange(),
            Angle = angle ?? new JudgmentNumericRange(),
            Score = score ?? new JudgmentNumericRange(),
            Gray = gray ?? new JudgmentNumericRange(),
            Contrast = contrast ?? new JudgmentNumericRange(),
            RelativeGray = relativeGray ?? new JudgmentNumericRange(),
            Roundness = roundness ?? new JudgmentNumericRange(),
            PositionEnabled = positionEnabled,
            PositionRegions = positionRegions?.ToList() ?? new List<JudgmentRegionShape>(),
            ClusterEnabled = clusterEnabled,
            ClusterCircle = clusterCircle,
            ClusterCount = clusterCount ?? new JudgmentNumericRange()
        };
        return JudgmentEvaluator.ConditionMatches(condition, document, sample);
    }

    public static IReadOnlyList<JudgmentRegion> GetRegions(JudgmentSample sample, string nodeId) =>
        sample.GetRegions(nodeId);

    public static IReadOnlyList<JudgmentLocation> GetLocations(JudgmentSample sample, string nodeId) =>
        sample.GetLocations(nodeId);

    public static IReadOnlyList<JudgmentOcrChar> GetOcrChars(JudgmentSample sample, string nodeId) =>
        sample.GetOcrChars(nodeId);

    public static IReadOnlyList<string> GetOcrStrings(JudgmentSample sample, string nodeId) =>
        sample.GetOcrStrings(nodeId);

    public static JudgmentClassResult GetClassResult(JudgmentSample sample, string nodeId) =>
        sample.GetClassResult(nodeId);
}
