using VzAiStudio.Core.Flow;

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 14 欄位條件評估器。條件內屬性預設且，條件之間預設且，支援非／取反與多類別優先順序。
/// 輸入節點固定參與。
/// </summary>
public static partial class JudgmentEvaluator
{
    public static JudgmentEvaluationResult Evaluate(JudgmentDocument document, JudgmentSample sample)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(sample);

        EnsureDefaults(document);
        EnsureInputParticipates(document);

        if (document.Mode == JudgmentMode.CSharpScript)
        {
            return new JudgmentEvaluationResult
            {
                Success = false,
                FinalClass = FallbackName(document),
                FinalColor = FallbackColor(document),
                Message = "目前啟用 C# 腳本模式，條件 UI 不會同時執行。",
                ModeUsed = "CSharpScript"
            };
        }

        if (!sample.HasInstanceFlow)
            return EvaluateRules(document, sample);
        return EvaluateInstances(document, sample);
    }

    private static JudgmentEvaluationResult EvaluateRules(JudgmentDocument document, JudgmentSample sample)
    {
        var ordered = document.Classes
            .OrderBy(c => c.Priority)
            .ThenBy(c => c.IsFallback ? 1 : 0)
            .ToList();

        foreach (var cls in ordered.Where(c => !c.IsFallback))
        {
            if (ClassMatches(cls, document, sample, out var matched))
            {
                return new JudgmentEvaluationResult
                {
                    Success = true,
                    FinalClass = cls.Name,
                    FinalColor = cls.Color,
                    Message = $"條件 UI 判定為「{cls.Name}」。",
                    ModeUsed = "UiConditions",
                    MatchedConditionIds = matched
                };
            }
        }

        var fallback = ordered.FirstOrDefault(c => c.IsFallback) ?? ordered.LastOrDefault();
        return new JudgmentEvaluationResult
        {
            Success = true,
            FinalClass = fallback?.Name ?? "OK",
            FinalColor = fallback?.Color ?? "#2ECC71",
            Message = $"沒有其他類別成立，使用兜底類別「{fallback?.Name ?? "OK"}」。",
            ModeUsed = "UiConditions"
        };
    }

    public static void EnsureDefaults(JudgmentDocument document)
    {
        document.Classes ??= new List<JudgmentClassRule>();
        document.Participants ??= new List<JudgmentParticipant>();
        if (document.Classes.Count == 0)
        {
            document.Classes.Add(new JudgmentClassRule { Name = "NG", Color = "#E74C3C", Priority = 0 });
            document.Classes.Add(new JudgmentClassRule { Name = "OK", Color = "#2ECC71", Priority = 1, IsFallback = true });
        }

        if (!document.Classes.Any(c => c.IsFallback))
        {
            var ok = document.Classes.FirstOrDefault(c => string.Equals(c.Name, "OK", StringComparison.OrdinalIgnoreCase));
            if (ok is null)
            {
                document.Classes.Add(new JudgmentClassRule
                {
                    Name = "OK",
                    Color = "#2ECC71",
                    Priority = document.Classes.Count,
                    IsFallback = true
                });
            }
            else
            {
                ok.IsFallback = true;
            }
        }

        int i = 0;
        foreach (var cls in document.Classes.OrderBy(c => c.Priority).ToList())
            cls.Priority = i++;
    }

    public static void EnsureInputParticipates(JudgmentDocument document)
    {
        foreach (var p in document.Participants)
        {
            if (p.IsInputLocked || string.Equals(p.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
            {
                p.IsInputLocked = true;
                p.Participates = true;
            }
        }
    }

    public static bool ConditionMatches(JudgmentCondition condition, JudgmentDocument document, JudgmentSample sample)
    {
        if (!IsModuleParticipating(document, condition.ModuleNodeId))
            return false;

        var node = sample.Resolve(condition.ModuleNodeId) ?? sample.Resolve(condition.ModuleDisplayName);
        bool positive = EvaluatePositive(condition, node, sample);
        return condition.IsNegated ? !positive : positive;
    }

    private static bool ClassMatches(
        JudgmentClassRule cls,
        JudgmentDocument document,
        JudgmentSample sample,
        out List<string> matched)
    {
        matched = new List<string>();
        if (cls.Conditions.Count == 0)
            return false;

        bool useAnd = cls.BetweenConditions != JudgmentLogic.Or;
        bool any = false;
        bool all = true;
        foreach (var condition in cls.Conditions)
        {
            bool ok = ConditionMatches(condition, document, sample);
            if (ok)
            {
                matched.Add(condition.Id);
                any = true;
            }
            else
            {
                all = false;
            }
        }

        return useAnd ? all : any;
    }

    private static bool EvaluatePositive(JudgmentCondition condition, JudgmentNodeResult? node, JudgmentSample sample)
    {
        var items = CollectItems(node);
        if (!string.IsNullOrWhiteSpace(condition.ClassName))
        {
            items = items.Where(i => string.Equals(i.ClassName, condition.ClassName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (node?.ClassResult is not null &&
                string.Equals(node.ClassResult.ClassName, condition.ClassName, StringComparison.OrdinalIgnoreCase) &&
                items.Count == 0)
            {
                items.Add(FromClass(node));
            }
        }

        var filtered = items.Where(item => ItemMatchesProperties(condition, item, sample)).ToList();

        if (condition.ClusterEnabled && condition.ClusterCircle is not null)
        {
            var circle = JudgmentGeometry.TwoPointCircle(
                condition.ClusterCircle.CircleX1, condition.ClusterCircle.CircleY1,
                condition.ClusterCircle.CircleX2, condition.ClusterCircle.CircleY2);
            int clustered = JudgmentGeometry.CountInsideRadius(
                filtered.Select(i => (i.CenterX, i.CenterY)),
                circle.Cx, circle.Cy, circle.Radius);
            if (!JudgmentGeometry.Compare(clustered, condition.ClusterCount.Enabled
                    ? condition.ClusterCount
                    : new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 1 }))
                return false;
        }

        if (condition.Count.Enabled)
            return JudgmentGeometry.Compare(filtered.Count, condition.Count);

        if (HasItemFilters(condition))
            return filtered.Count > 0;

        if (node?.ClassResult is not null && !string.IsNullOrWhiteSpace(condition.ClassName))
            return string.Equals(node.ClassResult.ClassName, condition.ClassName, StringComparison.OrdinalIgnoreCase);

        return items.Count > 0 || (node?.ClassResult is not null &&
                                   !string.Equals(node.ClassResult.Judgment, "OK", StringComparison.OrdinalIgnoreCase) &&
                                   !string.IsNullOrWhiteSpace(node.ClassResult.ClassName));
    }

    private static bool ItemMatchesProperties(JudgmentCondition condition, JudgmentRegion item, JudgmentSample sample)
    {
#if VZ_SHARED_RUNTIME
        // 產線端只在條件真的用到影像統計或缺基本幾何時才逐像素計算，結果不變。
        if (condition.Gray.Enabled || condition.Contrast.Enabled || condition.RelativeGray.Enabled || condition.Roundness.Enabled
            || condition.PositionEnabled || item.Area <= 0 || item.LongSide <= 0 || item.ShortSide <= 0)
            JudgmentImageMath.FillRegionStats(sample.Image, item);
#else
        JudgmentImageMath.FillRegionStats(sample.Image, item);
#endif
        var checks = new List<bool>();
        if (condition.Area.Enabled) checks.Add(JudgmentGeometry.Compare(item.Area, condition.Area));
        if (condition.LongSide.Enabled) checks.Add(JudgmentGeometry.Compare(item.LongSide, condition.LongSide));
        if (condition.ShortSide.Enabled) checks.Add(JudgmentGeometry.Compare(item.ShortSide, condition.ShortSide));
        if (condition.Angle.Enabled) checks.Add(JudgmentGeometry.Compare(item.AngleDeg, condition.Angle));
        if (condition.Score.Enabled) checks.Add(JudgmentGeometry.Compare(item.Score, condition.Score));
        if (condition.Gray.Enabled) checks.Add(JudgmentGeometry.Compare(item.MeanGray, condition.Gray));
        if (condition.Contrast.Enabled) checks.Add(JudgmentGeometry.Compare(item.Contrast, condition.Contrast));
        if (condition.RelativeGray.Enabled) checks.Add(JudgmentGeometry.Compare(item.RelativeGray, condition.RelativeGray));
        if (condition.Roundness.Enabled) checks.Add(JudgmentGeometry.Compare(item.Roundness, condition.Roundness));
        if (condition.PositionEnabled && condition.PositionRegions.Count > 0)
        {
            bool hit = condition.PositionRegions.Any(shape =>
                JudgmentGeometry.RegionContainsOrOverlaps(item, shape, condition.PositionMode));
            checks.Add(hit);
        }

        if (checks.Count == 0)
            return true;
        return condition.PropertyLogic == JudgmentLogic.Or ? checks.Any(v => v) : checks.All(v => v);
    }

    private static bool HasItemFilters(JudgmentCondition condition) =>
        condition.Area.Enabled || condition.LongSide.Enabled || condition.ShortSide.Enabled ||
        condition.Angle.Enabled || condition.Score.Enabled || condition.Gray.Enabled ||
        condition.Contrast.Enabled || condition.RelativeGray.Enabled || condition.Roundness.Enabled ||
        condition.PositionEnabled || !string.IsNullOrWhiteSpace(condition.ClassName);

    private static List<JudgmentRegion> CollectItems(JudgmentNodeResult? node)
    {
        var list = new List<JudgmentRegion>();
        if (node is null)
            return list;

        list.AddRange(node.Regions);
        foreach (var loc in node.Locations)
        {
            list.Add(new JudgmentRegion
            {
                NodeId = loc.NodeId,
                ClassName = loc.ClassName,
                CenterX = loc.X,
                CenterY = loc.Y,
                X = loc.X - Math.Max(1, loc.Width) * 0.5,
                Y = loc.Y - Math.Max(1, loc.Height) * 0.5,
                Width = Math.Max(1, loc.Width),
                Height = Math.Max(1, loc.Height),
                AngleDeg = loc.AngleDeg,
                Score = loc.Score,
                Area = Math.Max(1, loc.Width) * Math.Max(1, loc.Height),
                LongSide = Math.Max(Math.Max(1, loc.Width), Math.Max(1, loc.Height)),
                ShortSide = Math.Min(Math.Max(1, loc.Width), Math.Max(1, loc.Height))
            });
        }

        foreach (var ch in node.OcrChars)
        {
            list.Add(new JudgmentRegion
            {
                NodeId = ch.NodeId,
                ClassName = string.IsNullOrWhiteSpace(ch.ClassName) ? ch.Text : ch.ClassName,
                X = ch.X,
                Y = ch.Y,
                Width = ch.Width,
                Height = ch.Height,
                CenterX = ch.X + ch.Width * 0.5,
                CenterY = ch.Y + ch.Height * 0.5,
                AngleDeg = ch.AngleDeg,
                Score = ch.Score,
                Area = Math.Max(1, ch.Width * ch.Height)
            });
        }

        if (list.Count == 0 && node.ClassResult is not null)
            list.Add(FromClass(node));

        return list;
    }

    private static JudgmentRegion FromClass(JudgmentNodeResult node) => new()
    {
        NodeId = node.NodeId,
        ClassName = node.ClassResult?.ClassName ?? node.ClassResult?.Judgment ?? "",
        Score = node.ClassResult?.Score ?? 0,
        Area = 1,
        Width = 1,
        Height = 1
    };

    private static bool IsModuleParticipating(JudgmentDocument document, string moduleNodeId)
    {
        if (document.Participants.Count == 0)
            return true;
        var p = document.Participants.FirstOrDefault(x =>
            string.Equals(x.NodeId, moduleNodeId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.DisplayName, moduleNodeId, StringComparison.OrdinalIgnoreCase));
        if (p is null)
            return true;
        return p.Participates || p.IsInputLocked;
    }

    private static string FallbackName(JudgmentDocument document) =>
        document.Classes.FirstOrDefault(c => c.IsFallback)?.Name ?? "OK";

    private static string FallbackColor(JudgmentDocument document) =>
        document.Classes.FirstOrDefault(c => c.IsFallback)?.Color ?? "#2ECC71";
}
