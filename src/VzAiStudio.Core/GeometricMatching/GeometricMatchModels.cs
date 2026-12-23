namespace VzAiStudio.Core.GeometricMatching;

/// <summary>幾何匹配類別模板。每類一張，框須貼緊目標。</summary>
public sealed class GeometricMatchTemplate
{
    public byte ClassId { get; set; } = 1;
    public string Name { get; set; } = "模板";
    public string Color { get; set; } = "#3B9EFF";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 1;
    public byte[] Image { get; set; } = [];
    public byte[] Mask { get; set; } = [];
    public double SourceX { get; set; }
    public double SourceY { get; set; }
    public double SourceWidth { get; set; }
    public double SourceHeight { get; set; }
}

public sealed class GeometricMatchConfig
{
    public double AngleMinDeg { get; set; } = -30;
    public double AngleMaxDeg { get; set; } = 30;
    public double AngleStepDeg { get; set; } = 5;
    public double ScaleMin { get; set; } = 0.9;
    public double ScaleMax { get; set; } = 1.1;
    public double ScaleStep { get; set; } = 0.05;
    public double MinScore { get; set; } = 0.5;
    public int MaxOutputs { get; set; } = 8;
    public double NmsIou { get; set; } = 0.3;
    public int RoiX { get; set; }
    public int RoiY { get; set; }
    public int RoiW { get; set; }
    public int RoiH { get; set; }

    public void Clamp()
    {
        AngleStepDeg = Math.Clamp(AngleStepDeg, 0.5, 45);
        ScaleMin = Math.Clamp(ScaleMin, 0.2, 4);
        ScaleMax = Math.Clamp(ScaleMax, ScaleMin, 4);
        ScaleStep = Math.Clamp(ScaleStep, 0.01, 0.5);
        MinScore = Math.Clamp(MinScore, 0, 1);
        MaxOutputs = Math.Clamp(MaxOutputs, 1, 256);
        NmsIou = Math.Clamp(NmsIou, 0.05, 0.95);
        if (AngleMaxDeg < AngleMinDeg)
            (AngleMinDeg, AngleMaxDeg) = (AngleMaxDeg, AngleMinDeg);
    }
}

public sealed class GeometricMatchHit
{
    public byte ClassId { get; set; } = 1;
    public double X { get; set; }
    public double Y { get; set; }
    public double AngleDeg { get; set; }
    public double Scale { get; set; } = 1;
    public double Score { get; set; }
}

public sealed class GeometricMatchDocument
{
    public string Format { get; set; } = "vzgeo";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public List<GeometricMatchTemplate> Templates { get; set; } = new();
    public GeometricMatchConfig Config { get; set; } = new();
    public Dictionary<string, List<GeometricMatchHit>> LastResults { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
