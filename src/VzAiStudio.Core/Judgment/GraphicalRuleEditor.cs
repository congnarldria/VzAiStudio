namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 圖形化規則編輯：最終類別 → 條件群組（AND／NOT）→ 模組條件卡。
/// 與條件 UI 模型即時雙向同步，沒有任何 AI 模型時仍可 100% 獨立使用。
/// </summary>
public sealed class GraphicalRuleEditor
{
    public JudgmentDocument Document { get; private set; } = JudgmentDocument.CreateDefault("graph");

    public void Bind(JudgmentDocument document)
    {
        Document = document ?? JudgmentDocument.CreateDefault("graph");
        JudgmentEvaluator.EnsureDefaults(Document);
    }

    public IReadOnlyList<GraphicalRuleCard> BuildCards()
    {
        var cards = new List<GraphicalRuleCard>();
        foreach (var cls in Document.Classes.OrderBy(c => c.Priority))
        {
            var classCard = new GraphicalRuleCard
            {
                Kind = "class",
                Title = cls.Name,
                Subtitle = cls.IsFallback ? "兜底類別" : $"優先順序 {cls.Priority + 1}",
                Color = cls.Color,
                ClassId = cls.Id,
                Logic = cls.BetweenConditions
            };

            var group = new GraphicalRuleCard
            {
                Kind = "group",
                Title = cls.BetweenConditions == JudgmentLogic.Or ? "條件群組（OR）" : "條件群組（AND）",
                Subtitle = "條件之間預設為且",
                ClassId = cls.Id,
                Logic = cls.BetweenConditions
            };

            foreach (var condition in cls.Conditions)
            {
                group.Children.Add(new GraphicalRuleCard
                {
                    Kind = "module",
                    Title = string.IsNullOrWhiteSpace(condition.ModuleDisplayName) ? condition.ModuleNodeId : condition.ModuleDisplayName,
                    Subtitle = BuildConditionSubtitle(condition),
                    ClassId = cls.Id,
                    ConditionId = condition.Id,
                    Negate = condition.IsNegated,
                    Logic = condition.PropertyLogic
                });
            }

            classCard.Children.Add(group);
            cards.Add(classCard);
        }

        return cards;
    }

    public void AddClass(string name, string color)
    {
        Document.Classes.Add(new JudgmentClassRule
        {
            Name = string.IsNullOrWhiteSpace(name) ? "新類別" : name.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? "#E67E22" : color,
            Priority = Document.Classes.Count
        });
        JudgmentEvaluator.EnsureDefaults(Document);
    }

    public void RemoveClass(string classId)
    {
        var cls = Document.Classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null || cls.IsFallback)
            return;
        Document.Classes.Remove(cls);
        JudgmentEvaluator.EnsureDefaults(Document);
    }

    public void MoveClass(string classId, int delta)
    {
        var ordered = Document.Classes.OrderBy(c => c.Priority).ToList();
        int index = ordered.FindIndex(c => c.Id == classId);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= ordered.Count)
            return;
        (ordered[index].Priority, ordered[target].Priority) = (ordered[target].Priority, ordered[index].Priority);
        JudgmentEvaluator.EnsureDefaults(Document);
    }

    public JudgmentCondition AddCondition(string classId, string moduleNodeId, string moduleDisplayName)
    {
        var cls = Document.Classes.First(c => c.Id == classId);
        var condition = new JudgmentCondition
        {
            ModuleNodeId = moduleNodeId,
            ModuleDisplayName = moduleDisplayName
        };
        cls.Conditions.Add(condition);
        return condition;
    }

    public void RemoveCondition(string classId, string conditionId)
    {
        var cls = Document.Classes.FirstOrDefault(c => c.Id == classId);
        cls?.Conditions.RemoveAll(c => c.Id == conditionId);
    }

    public void ToggleNegate(string classId, string conditionId)
    {
        var condition = FindCondition(classId, conditionId);
        if (condition is null)
            return;
        condition.NegateModule = !condition.NegateModule;
        condition.Existence = condition.NegateModule ? JudgmentExistence.NotExists : JudgmentExistence.Exists;
    }

    public void ToggleBetweenLogic(string classId)
    {
        var cls = Document.Classes.FirstOrDefault(c => c.Id == classId);
        if (cls is null)
            return;
        cls.BetweenConditions = cls.BetweenConditions == JudgmentLogic.And ? JudgmentLogic.Or : JudgmentLogic.And;
    }

    public void SetThreshold(string classId, string conditionId, JudgmentFieldKind field, double min, bool enabled = true)
    {
        var condition = FindCondition(classId, conditionId);
        if (condition is null)
            return;
        var range = field switch
        {
            JudgmentFieldKind.Area => condition.Area,
            JudgmentFieldKind.LongSide => condition.LongSide,
            JudgmentFieldKind.ShortSide => condition.ShortSide,
            JudgmentFieldKind.Count => condition.Count,
            JudgmentFieldKind.Angle => condition.Angle,
            JudgmentFieldKind.Score => condition.Score,
            JudgmentFieldKind.Gray => condition.Gray,
            JudgmentFieldKind.Contrast => condition.Contrast,
            JudgmentFieldKind.RelativeGray => condition.RelativeGray,
            JudgmentFieldKind.Roundness => condition.Roundness,
            _ => null
        };
        if (range is null)
            return;
        range.Enabled = enabled;
        range.Min = min;
        range.Op = JudgmentCompareOp.GreaterThan;
    }

    public void SyncFromUi(JudgmentDocument uiDocument) => Bind(uiDocument);

    public JudgmentDocument SyncToUi() => Document;

    public string ToCSharp() => JudgmentCSharpGenerator.Generate(Document);

    private JudgmentCondition? FindCondition(string classId, string conditionId) =>
        Document.Classes.FirstOrDefault(c => c.Id == classId)?.Conditions.FirstOrDefault(c => c.Id == conditionId);

    private static string BuildConditionSubtitle(JudgmentCondition condition)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(condition.ClassName))
            parts.Add("類別 " + condition.ClassName);
        if (condition.Area.Enabled) parts.Add($"面積>{condition.Area.Min}");
        if (condition.Gray.Enabled) parts.Add($"灰階>{condition.Gray.Min}");
        if (condition.Count.Enabled) parts.Add($"數量 {condition.Count.Op} {condition.Count.Min}");
        if (condition.PositionEnabled) parts.Add($"位置 {condition.PositionRegions.Count} 區");
        if (condition.ClusterEnabled) parts.Add("聚集度");
        if (condition.IsNegated) parts.Add("非");
        return parts.Count == 0 ? "模組條件卡" : string.Join("，", parts);
    }
}
