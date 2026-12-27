namespace VzAiStudio.Core.Factory;

/// <summary>工廠模式影像來源。</summary>
public enum FactoryImportSource
{
    LocalFiles = 0,
    RegularInput = 1
}

/// <summary>工廠模式推理範圍。</summary>
public enum FactoryInferScope
{
    Branch = 0,
    Global = 1
}

/// <summary>工廠模式影像紀錄。驗證專用，不含標注。</summary>
public sealed class FactoryImageRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string? SourceProjectImageId { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public List<string> TagIds { get; set; } = new();
    public List<string> ViewTagIds { get; set; } = new();
    public bool Inferred { get; set; }
    public string PredictedClass { get; set; } = "";
    public bool PredictedOk { get; set; }
    public double MaxScore { get; set; }
    public double TotalArea { get; set; }
    public int DetectCount { get; set; }
}

public sealed class FactoryCatalogDocument
{
    public string Format { get; set; } = "vzfactory";
    public int FormatVersion { get; set; } = 1;
    public List<FactoryImageRecord> Images { get; set; } = new();
}

/// <summary>單一檢出區域／框／點的工廠統計列。</summary>
public sealed class FactoryDetectionItem
{
    public string ImageId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
    public double Area { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double Score { get; set; }
}

public sealed class FactoryImageResult
{
    public string ImageId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string PredictedClass { get; set; } = "";
    public bool PredictedOk { get; set; }
    public double ElapsedMs { get; set; }
    public List<FactoryDetectionItem> Items { get; set; } = new();
}

public sealed class FactoryResultDocument
{
    public string Format { get; set; } = "vzfactory-result";
    public int FormatVersion { get; set; } = 1;
    public List<FactoryImageResult> Results { get; set; } = new();
}

/// <summary>工廠篩選條件。</summary>
public sealed class FactoryFilterQuery
{
    public string? NameContains { get; set; }
    public List<string> ImageTagIds { get; set; } = new();
    public List<string> ViewTagIds { get; set; } = new();
    public bool? Inferred { get; set; }
    public bool? PredictedOk { get; set; }
    public bool? PredictedNg { get; set; }
    public string? PredictedClass { get; set; }
    public double? MinScore { get; set; }
    public double? MaxScore { get; set; }
    public double? MinArea { get; set; }
    public double? MaxArea { get; set; }
    public int? MinDetectCount { get; set; }
    public int? MaxDetectCount { get; set; }
}

public sealed class FactoryStatRow
{
    public string Dimension { get; set; } = "";
    public string Key { get; set; } = "";
    public int Count { get; set; }
    public double Sum { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double Mean { get; set; }
}

public sealed class FactoryConfusionMatrix
{
    public bool RegionLevel { get; set; }
    public bool Probability { get; set; }
    public List<string> PredictedLabels { get; set; } = new();
    public List<double> Values { get; set; } = new();
    public int Total { get; set; }
}

public static class FactoryStatDimensions
{
    public static IReadOnlyList<string> ForType(string typeId) => typeId switch
    {
        "segment" or "measurement" or "blob-analysis" or "region-calc" or "custom-region" => ["類別", "位置", "面積", "長邊", "短邊"],
        "unsuper-segment" or "el-unsuper-segment" => ["位置", "面積", "長邊", "短邊"],
        "location" or "geometry-match" => ["類別", "位置", "寬度", "高度", "角度"],
        "assembly-check" or "el-assembly-check" => ["類別", "位置", "寬度", "高度", "角度"],
        "ocr" or "el-ocr" or "barcode" => ["類別", "位置"],
        "detection" or "vlm-detection" => ["類別", "位置", "寬度", "高度"],
        "classify" or "unsuper-classify" or "el-classify" or "el-anomaly-classify" or "el-unsuper-classify"
            => ["類別"],
        _ => ["類別", "位置"]
    };
}
