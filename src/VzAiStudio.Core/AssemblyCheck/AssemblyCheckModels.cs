using VzAiStudio.Core.Location;

namespace VzAiStudio.Core.AssemblyCheck;

/// <summary>布局模板中的一個矩形區。</summary>
public sealed class LayoutRegion
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "區域";
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double Width { get; set; } = 40;
    public double Height { get; set; } = 40;
    public List<LayoutClassExpectation> Expectations { get; set; } = new();
}

public sealed class LayoutClassExpectation
{
    public byte ClassId { get; set; } = 1;
    public int ExpectedCount { get; set; } = 1;
}

public sealed class LayoutTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "布局模板";
    public List<LayoutRegion> Regions { get; set; } = new();
}

public sealed class LayoutMismatch
{
    public string RegionName { get; set; } = "";
    public byte ClassId { get; set; }
    public int Expected { get; set; }
    public int Actual { get; set; }
}

public sealed class LayoutCheckResult
{
    public bool Ok { get; set; }
    public List<LayoutMismatch> Mismatches { get; set; } = new();
    public string Summary { get; set; } = "";
}

public sealed class AssemblyAnnotationDocument
{
    public string Format { get; set; } = "vzasm";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public LocationPalette Palette { get; set; } = new();
    public List<LayoutTemplate> Layouts { get; set; } = new();
    public Dictionary<string, LocationImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>EL 裝配檢查：同類框保持相同寬高。</summary>
public sealed class ElAssemblyBox
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Score { get; set; } = 1;
    public string ViewId { get; set; } = "full";
}

public sealed class ElAssemblyClassRule
{
    public byte ClassId { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#3B9EFF";
    public int MinCount { get; set; } = 1;
    public int MaxCount { get; set; } = 1;
    public string ViewId { get; set; } = "";
}

public sealed class ElAssemblyDocument
{
    public string Format { get; set; } = "vzelasm";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public List<ElAssemblyClassRule> Rules { get; set; } = new();
    public bool RotationAugment { get; set; }
    public double ScoreThreshold { get; set; }
    public double RecommendedThreshold { get; set; }
    public Dictionary<string, ElAssemblyImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElAssemblyImageRecord
{
    public string ImageId { get; set; } = "";
    public List<ElAssemblyBox> Boxes { get; set; } = new();
}

public sealed class ElAssemblyPrototype
{
    public byte ClassId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public float[] Hog { get; set; } = [];
    public float[] Gray { get; set; } = [];
}

public sealed class ElAssemblyModel
{
    public List<ElAssemblyPrototype> Prototypes { get; set; } = new();
    public Dictionary<byte, (double Width, double Height)> ClassSize { get; set; } = new();
    public double RecommendedThreshold { get; set; }
    public bool RotationAugment { get; set; }
}

public sealed class ElAssemblyInferResult
{
    public bool Ok { get; set; }
    public List<ElAssemblyBox> Detections { get; set; } = new();
    public List<string> Details { get; set; } = new();
    public double UsedThreshold { get; set; }
}
