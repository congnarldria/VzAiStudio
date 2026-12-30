using System.Text.Json;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>LabelMe／X-AnyLabeling 相容的單張影像標註文件。</summary>
public sealed class LabelmeDocument
{
    public string Version { get; set; } = "5.5.0";
    public Dictionary<string, bool> Flags { get; set; } = new(StringComparer.Ordinal);
    public List<LabelmeShapeRecord> Shapes { get; set; } = [];
    public string ImagePath { get; set; } = "";
    public string? ImageData { get; set; }
    public int ImageHeight { get; set; }
    public int ImageWidth { get; set; }

    /// <summary>X-AnyLabeling 影像層級說明。</summary>
    public string? Description { get; set; }

    /// <summary>X-AnyLabeling 審核狀態。</summary>
    public bool? Checked { get; set; }

    /// <summary>其餘未建模欄位，讀寫時原樣保留。</summary>
    public Dictionary<string, JsonElement> Extra { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>單一形狀。涵蓋 LabelMe 與 X-AnyLabeling 的欄位。</summary>
public sealed class LabelmeShapeRecord
{
    public string Label { get; set; } = "";
    public List<(double X, double Y)> Points { get; set; } = [];
    public int? GroupId { get; set; }
    public string? Description { get; set; }
    public string ShapeType { get; set; } = "polygon";
    public Dictionary<string, bool> Flags { get; set; } = new(StringComparer.Ordinal);
    public bool Difficult { get; set; }
    public Dictionary<string, JsonElement> Attributes { get; set; } = new(StringComparer.Ordinal);
    public double? Score { get; set; }
    public double? Direction { get; set; }
    public JsonElement? Mask { get; set; }
    public JsonElement? KieLinking { get; set; }

    /// <summary>其餘未建模欄位，讀寫時原樣保留。</summary>
    public Dictionary<string, JsonElement> Extra { get; set; } = new(StringComparer.Ordinal);

    public bool IsHole =>
        Flags.TryGetValue(LabelmeJsonCodec.HoleFlagName, out var hole) && hole
        || string.Equals(Description, LabelmeJsonCodec.HoleDescription, StringComparison.Ordinal)
        || Label.EndsWith(LabelmeJsonCodec.HoleLabelSuffix, StringComparison.Ordinal);

    public LabelmeShapeRecord Clone() => new()
    {
        Label = Label,
        Points = [.. Points],
        GroupId = GroupId,
        Description = Description,
        ShapeType = ShapeType,
        Flags = new Dictionary<string, bool>(Flags, StringComparer.Ordinal),
        Difficult = Difficult,
        Attributes = new Dictionary<string, JsonElement>(Attributes, StringComparer.Ordinal),
        Score = Score,
        Direction = Direction,
        Mask = Mask,
        KieLinking = KieLinking,
        Extra = new Dictionary<string, JsonElement>(Extra, StringComparer.Ordinal)
    };
}
