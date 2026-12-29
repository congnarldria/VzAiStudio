namespace VzAiStudio.Core.Judgment;

/// <summary>把同一張原圖各個體的結果合成一個最終判定，並保留每個個體的結果。</summary>
public static partial class JudgmentEvaluator
{
    /// <summary>把「自動」換成實際採用的方式。</summary>
    public static JudgmentAggregation ResolveAggregation(JudgmentDocument document)
    {
        if (document.Aggregation != JudgmentAggregation.Auto) return document.Aggregation;
        bool any = document.Classes != null && document.Classes.Any(c => !c.IsFallback && c.Conditions != null && c.Conditions.Count > 0);
        return any ? JudgmentAggregation.WholeImage : JudgmentAggregation.AnyInstanceDefect;
    }

    public static bool IsOkName(string? name)
    {
        name ??= "";
        return name.StartsWith("OK", StringComparison.OrdinalIgnoreCase) || name == "良品" || name == "合格";
    }

    private static bool IsNgName(string? name)
    {
        name ??= "";
        return name.StartsWith("NG", StringComparison.OrdinalIgnoreCase) || name.IndexOf("不良", StringComparison.Ordinal) >= 0;
    }

    private static JudgmentEvaluationResult EvaluateInstances(JudgmentDocument document, JudgmentSample sample)
    {
        var mode = ResolveAggregation(document);
        var nodes = sample.Nodes.Values.Distinct().ToList();
        var scoped = nodes.Where(n => n.PerInstance).ToList();
        var ng = document.Classes.Where(c => IsNgName(c.Name)).OrderBy(c => c.Priority).FirstOrDefault()
                 ?? new JudgmentClassRule { Name = "NG", Color = "#E74C3C" };
        var ok = document.Classes.Where(c => IsOkName(c.Name)).OrderBy(c => c.Priority).FirstOrDefault()
                 ?? new JudgmentClassRule { Name = "OK", Color = "#2ECC71" };

        var list = new List<JudgmentInstance>();
        var perInstance = new List<JudgmentEvaluationResult>();
        foreach (var source in sample.Instances)
        {
            var inst = source.Clone();
            inst.Defects.Clear();
            foreach (var n in scoped)
            {
                if (IgnoresDefects(n)) continue;
                inst.Defects.AddRange(n.Regions.Where(r => r.InstanceIndex == inst.Index));
                foreach (var c in n.InstanceClasses.Where(c => c.InstanceIndex == inst.Index && IsNgClassResult(c)))
                    inst.Defects.Add(new JudgmentRegion { NodeId = n.NodeId, ClassName = c.ClassName, Score = c.Score, InstanceIndex = inst.Index,
                        X = inst.X, Y = inst.Y, Width = inst.Width, Height = inst.Height, CenterX = inst.X + inst.Width / 2, CenterY = inst.Y + inst.Height / 2 });
            }
            inst.DefectCount = inst.Defects.Count;
            if (mode == JudgmentAggregation.PerInstanceRules)
            {
                var r = EvaluateRules(document, ForInstance(sample, nodes, inst.Index));
                perInstance.Add(r);
                inst.FinalClass = r.FinalClass;
                inst.IsOk = IsOkName(r.FinalClass);
            }
            else
            {
                inst.IsOk = inst.DefectCount == 0;
                inst.FinalClass = inst.IsOk ? ok.Name : ng.Name;
            }
            list.Add(inst);
        }

        JudgmentEvaluationResult result;
        if (mode == JudgmentAggregation.WholeImage) result = EvaluateRules(document, sample);
        else if (mode == JudgmentAggregation.PerInstanceRules && list.Count > 0)
        {
            // 只要有一個個體不合格就採不合格的結果；同級再取優先順序最高者。
            int Rank(JudgmentEvaluationResult r)
            {
                var c = document.Classes.FirstOrDefault(k => k.Name == r.FinalClass);
                return c == null || c.IsFallback ? int.MaxValue : c.Priority;
            }
            var best = perInstance.OrderBy(r => IsOkName(r.FinalClass) ? 1 : 0).ThenBy(Rank).First();
            result = new JudgmentEvaluationResult { Success = true, FinalClass = best.FinalClass, FinalColor = best.FinalColor,
                ModeUsed = "PerInstanceRules", MatchedConditionIds = perInstance.SelectMany(r => r.MatchedConditionIds).Distinct().ToList() };
            result.Message = $"逐一個體套用條件，判定為「{result.FinalClass}」。";
        }
        else
        {
            bool bad = list.Count == 0 ? sample.NgWhenNoInstance : list.Any(i => !i.IsOk);
            // 不在個體內、但同樣參與判定的整圖模組，有缺陷也算 NG。
            if (!bad && mode == JudgmentAggregation.AnyInstanceDefect)
                bad = nodes.Any(n => !n.PerInstance && !IgnoresDefects(n)
                    && (n.Regions.Count > 0 || IsNgClassResult(n.ClassResult)));
            var pick = bad ? ng : ok;
            result = new JudgmentEvaluationResult { Success = true, FinalClass = pick.Name, FinalColor = pick.Color, ModeUsed = "AnyInstanceDefect",
                Message = list.Count == 0 ? $"沒有可檢查的個體，判定為「{pick.Name}」。" : $"判定為「{pick.Name}」。" };
        }
        result.Instances = list;
        if (list.Count > 0)
            result.Message += $" 共 {list.Count} 個個體，{list.Count(i => !i.IsOk)} 個不合格。";
        return result;
    }

    private static bool IgnoresDefects(JudgmentNodeResult n) =>
        n.IsLocateTarget || n.TypeId is "input" or "view-converter" or "integration" or "location" or "ocr" or "el-ocr" or "assembly-check" or "geometry-match";

    private static bool IsNgClassResult(JudgmentClassResult? c) => c != null && (IsNgName(c.Judgment) || IsNgName(c.ClassName));

    /// <summary>
    /// 只保留指定個體的結果。整圖執行的節點屬於整張圖，維持原樣。
    /// </summary>
    private static JudgmentSample ForInstance(JudgmentSample sample, List<JudgmentNodeResult> nodes, int index)
    {
        var slice = new List<JudgmentNodeResult>();
        foreach (var n in nodes)
        {
            if (!n.PerInstance) { slice.Add(n); continue; }
            var one = new JudgmentNodeResult
            {
                NodeId = n.NodeId, DisplayName = n.DisplayName, TypeId = n.TypeId, SourceNote = n.SourceNote, IsLocateTarget = n.IsLocateTarget,
                Regions = n.Regions.Where(r => r.InstanceIndex == index).ToList(),
                Locations = n.Locations.Where(r => r.InstanceIndex == index).ToList(),
                OcrChars = n.OcrChars.Where(r => r.InstanceIndex == index).ToList(),
                OcrStrings = n.OcrChars.Any(r => r.InstanceIndex == index)
                    ? new List<string> { string.Concat(n.OcrChars.Where(r => r.InstanceIndex == index).Select(r => r.Text)) } : new List<string>(),
                ClassResult = n.InstanceClasses.FirstOrDefault(c => c.InstanceIndex == index)
            };
            slice.Add(one);
        }
        return new JudgmentSample(sample.ImageId, sample.Image, slice);
    }
}
