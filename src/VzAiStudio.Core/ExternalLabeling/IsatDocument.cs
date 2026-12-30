using System.Text.Json;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>ISAT 官方 JSON 標註文件。</summary>
public sealed class IsatDocument
{
    public IsatInfo Info { get; set; } = new();
    public List<IsatObjectRecord> Objects { get; set; } = [];
    public Dictionary<string, JsonElement> Extra { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>ISAT info 區塊。</summary>
public sealed class IsatInfo
{
    public string Description { get; set; } = "ISAT";
    public string Folder { get; set; } = "";
    public string Name { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Depth { get; set; } = 3;
    public string Note { get; set; } = "";
}

/// <summary>ISAT 單一物件。</summary>
public sealed class IsatObjectRecord
{
    public string Category { get; set; } = "";
    public int Group { get; set; }
    public List<(double X, double Y)> Segmentation { get; set; } = [];
    public double Area { get; set; }
    public double Layer { get; set; } = 1;
    public double[] Bbox { get; set; } = [0, 0, 0, 0];
    public bool IsCrowd { get; set; }
    public string Note { get; set; } = "";
    public string ShapeType { get; set; } = "polygon";
    public Dictionary<string, JsonElement> Extra { get; set; } = new(StringComparer.Ordinal);

    public bool IsHole =>
        string.Equals(Note, IsatJsonCodec.HoleNote, StringComparison.Ordinal)
        || Category.EndsWith(LabelmeJsonCodec.HoleLabelSuffix, StringComparison.Ordinal);
}
