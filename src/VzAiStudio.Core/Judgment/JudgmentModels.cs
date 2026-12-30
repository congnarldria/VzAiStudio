using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Judgment;

/// <summary>二維點（影像座標）。</summary>
public readonly record struct JudgmentPoint(double X, double Y);

/// <summary>綜合判定用的單一區域或多邊形。</summary>
public sealed class JudgmentRegionShape
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "區域";
    public List<JudgmentPoint> Points { get; set; } = new();
    public double CircleX1 { get; set; }
    public double CircleY1 { get; set; }
    public double CircleX2 { get; set; }
    public double CircleY2 { get; set; }
    public bool IsTwoPointCircle { get; set; }

    public JudgmentRegionShape Clone() => new()
    {
        Id = Id,
        Name = Name,
        Points = Points.ToList(),
        CircleX1 = CircleX1,
        CircleY1 = CircleY1,
        CircleX2 = CircleX2,
        CircleY2 = CircleY2,
        IsTwoPointCircle = IsTwoPointCircle
    };
}

/// <summary>數值門檻。未啟用時評估器略過該欄位。</summary>
public sealed class JudgmentNumericRange
{
    public bool Enabled { get; set; }
    public JudgmentCompareOp Op { get; set; } = JudgmentCompareOp.GreaterThan;
    public double Min { get; set; }
    public double Max { get; set; }

    public JudgmentNumericRange Clone() => new()
    {
        Enabled = Enabled,
        Op = Op,
        Min = Min,
        Max = Max
    };
}

/// <summary>最終判定類別。預設含 NG 與兜底 OK。</summary>
public sealed class JudgmentClassRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "NG";
    public string Color { get; set; } = "#E74C3C";
    public int Priority { get; set; }
    public bool IsFallback { get; set; }
    public JudgmentLogic BetweenConditions { get; set; } = JudgmentLogic.And;
    public List<JudgmentCondition> Conditions { get; set; } = new();

    public JudgmentClassRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Color = Color,
        Priority = Priority,
        IsFallback = IsFallback,
        BetweenConditions = BetweenConditions,
        Conditions = Conditions.Select(c => c.Clone()).ToList()
    };
}

/// <summary>單一條件。條件內屬性預設「且」。</summary>
public sealed class JudgmentCondition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ModuleNodeId { get; set; } = "";
    public string ModuleDisplayName { get; set; } = "";
    public string ClassName { get; set; } = "";
    public JudgmentExistence Existence { get; set; } = JudgmentExistence.Exists;
    public bool NegateModule { get; set; }
    public JudgmentLogic PropertyLogic { get; set; } = JudgmentLogic.And;
    public JudgmentNumericRange Area { get; set; } = new();
    public JudgmentNumericRange LongSide { get; set; } = new();
    public JudgmentNumericRange ShortSide { get; set; } = new();
    public JudgmentNumericRange Count { get; set; } = new();
    public JudgmentNumericRange Angle { get; set; } = new();
    public JudgmentNumericRange Score { get; set; } = new();
    public JudgmentNumericRange Gray { get; set; } = new();
    public JudgmentNumericRange Contrast { get; set; } = new();
    public JudgmentNumericRange RelativeGray { get; set; } = new();
    public JudgmentNumericRange Roundness { get; set; } = new();
    public bool PositionEnabled { get; set; }
    public JudgmentPositionMode PositionMode { get; set; } = JudgmentPositionMode.Inside;
    public List<JudgmentRegionShape> PositionRegions { get; set; } = new();
    public bool ClusterEnabled { get; set; }
    public JudgmentRegionShape? ClusterCircle { get; set; }
    public JudgmentNumericRange ClusterCount { get; set; } = new() { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 2 };

    public bool IsNegated => NegateModule || Existence == JudgmentExistence.NotExists;

    public JudgmentCondition Clone() => new()
    {
        Id = Id,
        ModuleNodeId = ModuleNodeId,
        ModuleDisplayName = ModuleDisplayName,
        ClassName = ClassName,
        Existence = Existence,
        NegateModule = NegateModule,
        PropertyLogic = PropertyLogic,
        Area = Area.Clone(),
        LongSide = LongSide.Clone(),
        ShortSide = ShortSide.Clone(),
        Count = Count.Clone(),
        Angle = Angle.Clone(),
        Score = Score.Clone(),
        Gray = Gray.Clone(),
        Contrast = Contrast.Clone(),
        RelativeGray = RelativeGray.Clone(),
        Roundness = Roundness.Clone(),
        PositionEnabled = PositionEnabled,
        PositionMode = PositionMode,
        PositionRegions = PositionRegions.Select(r => r.Clone()).ToList(),
        ClusterEnabled = ClusterEnabled,
        ClusterCircle = ClusterCircle?.Clone(),
        ClusterCount = ClusterCount.Clone()
    };
}

/// <summary>參與綜合判定的節點。輸入節點固定勾選。</summary>
public sealed class JudgmentParticipant
{
    public string NodeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string TypeId { get; set; } = "";
    public bool Participates { get; set; } = true;
    public bool IsInputLocked { get; set; }
}

/// <summary>單一綜合判定節點的持久化文件。</summary>
public sealed class JudgmentDocument
{
    public string Format { get; set; } = "vzjudge";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public JudgmentMode Mode { get; set; } = JudgmentMode.UiConditions;
    /// <summary>多個個體結果的合成方式。</summary>
    public JudgmentAggregation Aggregation { get; set; } = JudgmentAggregation.Auto;
    public List<JudgmentClassRule> Classes { get; set; } = new();
    public List<JudgmentParticipant> Participants { get; set; } = new();
    public string ScriptSource { get; set; } = JudgmentDocument.DefaultScript;
    public string LastFinalClass { get; set; } = "";
    public string LastFinalColor { get; set; } = "#7D8798";

    public const string DefaultScript =
        """
        // 綜合判定 C# 腳本。入口必須回傳單一字串類別名稱。
        public static string IntegrationClassifier(JudgmentSample sample)
        {
            var regions = sample.GetRegions("segment-1");
            if (regions.Count > 0)
                return "NG";
            return "OK";
        }
        """;

    public static JudgmentDocument CreateDefault(string nodeId)
    {
        return new JudgmentDocument
        {
            NodeId = nodeId,
            Classes =
            [
                new JudgmentClassRule { Name = "NG", Color = "#E74C3C", Priority = 0, IsFallback = false },
                new JudgmentClassRule { Name = "OK", Color = "#2ECC71", Priority = 1, IsFallback = true }
            ]
        };
    }

    public JudgmentDocument Clone() => new()
    {
        Format = Format,
        FormatVersion = FormatVersion,
        NodeId = NodeId,
        Mode = Mode,
        Aggregation = Aggregation,
        Classes = Classes.Select(c => c.Clone()).ToList(),
        Participants = Participants.Select(p => new JudgmentParticipant
        {
            NodeId = p.NodeId,
            DisplayName = p.DisplayName,
            TypeId = p.TypeId,
            Participates = p.Participates,
            IsInputLocked = p.IsInputLocked
        }).ToList(),
        ScriptSource = ScriptSource,
        LastFinalClass = LastFinalClass,
        LastFinalColor = LastFinalColor
    };
}

/// <summary>腳本與條件 UI 共用的區域結果。</summary>
public sealed class JudgmentRegion
{
    public string NodeId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public double Area { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double AngleDeg { get; set; }
    public double Score { get; set; } = 1;
    public double MeanGray { get; set; }
    public double Contrast { get; set; }
    public double RelativeGray { get; set; }
    public double Roundness { get; set; }
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Perimeter { get; set; }
    public List<JudgmentPoint> Contour { get; set; } = new();
    public List<int> PixelIndices { get; set; } = new();
    /// <summary>所屬個體索引；-1 表示不屬於特定個體。</summary>
    public int InstanceIndex { get; set; } = -1;
}

/// <summary>定位／幾何匹配／裝配檢查結果。</summary>
public sealed class JudgmentLocation
{
    public string NodeId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double AngleDeg { get; set; }
    public double Scale { get; set; } = 1;
    public int InstanceIndex { get; set; } = -1;
    public double Score { get; set; } = 1;
    public double Width { get; set; }
    public double Height { get; set; }
}

/// <summary>OCR 字元。</summary>
public sealed class JudgmentOcrChar
{
    public string NodeId { get; set; } = "";
    public string Text { get; set; } = "";
    public int InstanceIndex { get; set; } = -1;
    public string ClassName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
    public double Score { get; set; } = 1;
}

/// <summary>分類結果。</summary>
public sealed class JudgmentClassResult
{
    public string NodeId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public double Score { get; set; }
    public string Judgment { get; set; } = "";
    public int InstanceIndex { get; set; } = -1;
}

/// <summary>單一節點在一張圖上的綜合結果。</summary>
public sealed class JudgmentNodeResult
{
    public string NodeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string TypeId { get; set; } = "";
    public List<string> ClassNames { get; set; } = new();
    public List<JudgmentRegion> Regions { get; set; } = new();
    public List<JudgmentLocation> Locations { get; set; } = new();
    public List<JudgmentOcrChar> OcrChars { get; set; } = new();
    public List<string> OcrStrings { get; set; } = new();
    public JudgmentClassResult? ClassResult { get; set; }
    public string SourceNote { get; set; } = "";
    /// <summary>此節點的角色是「定位目標」，區域代表找到的個體而不是缺陷。明確引用它的條件仍可讀取這些區域。</summary>
    public bool IsLocateTarget { get; set; }
    /// <summary>此節點是否在各個體的裁切圖內執行。</summary>
    public bool PerInstance { get; set; }
    /// <summary>各個體的分類結果。</summary>
    public List<JudgmentClassResult> InstanceClasses { get; set; } = new();
}

/// <summary>腳本可讀的影像尺寸與灰階。</summary>
public sealed class JudgmentImage
{
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] GrayPixels { get; init; } = [];

    public byte GetGray(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || GrayPixels.Length < Width * Height)
            return 0;
        return GrayPixels[y * Width + x];
    }

    public static JudgmentImage FromRgb(RgbImageBuffer buffer)
    {
        var gray = new byte[buffer.Width * buffer.Height];
        for (int y = 0; y < buffer.Height; y++)
        {
            for (int x = 0; x < buffer.Width; x++)
                gray[y * buffer.Width + x] = buffer.Gray(x, y);
        }

        return new JudgmentImage { Width = buffer.Width, Height = buffer.Height, GrayPixels = gray };
    }

    public static JudgmentImage Empty(int width, int height) =>
        new() { Width = Math.Max(1, width), Height = Math.Max(1, height), GrayPixels = new byte[Math.Max(1, width) * Math.Max(1, height)] };
}

/// <summary>
/// C# 腳本入口參數。對齊 CodeGuide 的樣本物件，但改為 C#。
/// </summary>
public sealed class JudgmentSample
{
    private readonly Dictionary<string, JudgmentNodeResult> _nodes;

    public JudgmentSample(string imageId, JudgmentImage image, IEnumerable<JudgmentNodeResult> nodes)
    {
        ImageId = imageId ?? "";
        Image = image ?? JudgmentImage.Empty(1, 1);
        _nodes = new Dictionary<string, JudgmentNodeResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.NodeId))
                _nodes[node.NodeId] = node;
            if (!string.IsNullOrWhiteSpace(node.DisplayName))
                _nodes[node.DisplayName] = node;
        }
    }

    public string ImageId { get; }
    public JudgmentImage Image { get; }
    /// <summary>此影像是否走「找出個體再逐一檢查」的流程。</summary>
    public bool HasInstanceFlow { get; set; }
    /// <summary>找不到任何個體時是否在個體合成模式下判 NG。</summary>
    public bool NgWhenNoInstance { get; set; } = true;
    /// <summary>此影像的各個體。</summary>
    public List<JudgmentInstance> Instances { get; } = new();
    public IReadOnlyDictionary<string, JudgmentNodeResult> Nodes => _nodes;

    public IReadOnlyList<JudgmentRegion> GetRegions(string nodeId) =>
        Resolve(nodeId)?.Regions ?? [];

    public IReadOnlyList<JudgmentLocation> GetLocations(string nodeId) =>
        Resolve(nodeId)?.Locations ?? [];

    public IReadOnlyList<JudgmentOcrChar> GetOcrChars(string nodeId) =>
        Resolve(nodeId)?.OcrChars ?? [];

    public IReadOnlyList<string> GetOcrStrings(string nodeId) =>
        Resolve(nodeId)?.OcrStrings ?? [];

    public JudgmentClassResult GetClassResult(string nodeId) =>
        Resolve(nodeId)?.ClassResult ?? new JudgmentClassResult { NodeId = nodeId ?? "" };

    public JudgmentNodeResult? Resolve(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return null;
        if (_nodes.TryGetValue(nodeId.Trim(), out var exact))
            return exact;

        return _nodes.Values.FirstOrDefault(n =>
            string.Equals(n.DisplayName, nodeId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(n.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>一次綜合判定的輸出。</summary>
public sealed class JudgmentEvaluationResult
{
    public bool Success { get; set; }
    public string FinalClass { get; set; } = "OK";
    public string FinalColor { get; set; } = "#2ECC71";
    public string Message { get; set; } = "";
    public string ModeUsed { get; set; } = "";
    public List<string> MatchedConditionIds { get; set; } = new();
    /// <summary>每個個體的判定與框。</summary>
    public List<JudgmentInstance> Instances { get; set; } = new();
}

/// <summary>綜合判定中的一個個體，矩形為原圖座標。</summary>
public sealed class JudgmentInstance
{
    public int Index { get; set; }
    public string SourceNodeId { get; set; } = "";
    public string ViewId { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double CropWidth { get; set; }
    public double CropHeight { get; set; }
    public double Score { get; set; }
    public int DefectCount { get; set; }
    public bool IsOk { get; set; } = true;
    public string FinalClass { get; set; } = "OK";
    public List<JudgmentRegion> Defects { get; set; } = new();

    public JudgmentInstance Clone()
    {
        var c = (JudgmentInstance)MemberwiseClone();
        c.Defects = new List<JudgmentRegion>(Defects);
        return c;
    }
}

/// <summary>腳本編譯或執行結果。</summary>
public sealed class JudgmentScriptResult
{
    public bool Success { get; set; }
    public string FinalClass { get; set; } = "";
    public string Message { get; set; } = "";
    public int ErrorLine { get; set; }
    public bool TimedOut { get; set; }
    public bool SandboxBlocked { get; set; }
}

/// <summary>判定標準函數。</summary>
public sealed class JudgmentLibraryFunction
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新函數";
    public string Source { get; set; } = "public static bool Example()\n{\n    return true;\n}\n";
    public bool Registered { get; set; } = true;
}

/// <summary>函數庫文件。共用設定與專案快照共用同一結構。</summary>
public sealed class JudgmentFunctionLibraryDocument
{
    public string Format { get; set; } = "vzjfn";
    public int FormatVersion { get; set; } = 1;
    public List<JudgmentLibraryFunction> Functions { get; set; } = new();
}

/// <summary>AI Agent 草稿。產生後必須由使用者檢視再套用。</summary>
public sealed class JudgmentAiDraft
{
    public bool Success { get; set; }
    public bool IsDraft { get; set; } = true;
    public JudgmentAiAgentMode Mode { get; set; } = JudgmentAiAgentMode.OfflineRuleGenerator;
    public string ModeHonestyText { get; set; } = "";
    public string Message { get; set; } = "";
    public JudgmentDocument? UiDocument { get; set; }
    public string ScriptSource { get; set; } = "";
}

/// <summary>本機／自訂 OpenAI-compatible 端點設定。金鑰不進版控。</summary>
public sealed class JudgmentLlmSettings
{
    public string BaseUrl { get; set; } = "";
    public string ModelName { get; set; } = "";
    public string ApiKeyEnvironmentVariable { get; set; } = "VZ_LLM_API_KEY";
}

/// <summary>圖形化編輯卡片。</summary>
public sealed class GraphicalRuleCard
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "class";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Color { get; set; } = "#E74C3C";
    public string ClassId { get; set; } = "";
    public string ConditionId { get; set; } = "";
    public bool Negate { get; set; }
    public JudgmentLogic Logic { get; set; } = JudgmentLogic.And;
    public List<GraphicalRuleCard> Children { get; set; } = new();
}
