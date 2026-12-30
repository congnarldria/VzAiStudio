namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>SAM 智能標注可直接顯示給使用者的錯誤。</summary>
public sealed class SamException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>一個提示點（影像像素座標）。Positive 為正點，否則為負點。</summary>
public readonly record struct SamPoint(int X, int Y, bool Positive);

/// <summary>float32 張量。</summary>
public sealed record SamTensor(string Name, float[] Data, long[] Shape);

/// <summary>decoder 的原始輸出：Count 張 Size×Size 的 logits 與各自的預估 IoU。</summary>
public sealed record SamDecoderOutput(float[] LowResMasks, float[] Scores);

/// <summary>局部裁切放大設定：針對微小缺陷（例如 5px 紅鏽、細牙傷）先擴框裁切再跑 SAM，避免 256×256 低解析度遮罩吃掉細節。</summary>
public sealed class SamCropRefinementOptions
{
    public static SamCropRefinementOptions Default { get; } = new();

    /// <summary>是否啟用微小缺陷框的局部裁切放大。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>框四邊各自向外擴張的比例（0.5 表示左右各擴寬度的 50%、上下各擴高度的 50%）。</summary>
    public double ExpandRatio { get; init; } = 0.5;

    /// <summary>裁切 ROI 的最小邊長（像素），確保極小缺陷仍有足夠周圍背景上下文。</summary>
    public int MinCropSide { get; init; } = 64;

    /// <summary>當框面積佔原圖比例小於等於此值，或最大邊小於等於 SmallBoxMaxSidePx 時觸發局部裁切。</summary>
    public double MaxBoxAreaRatio { get; init; } = 0.25;

    /// <summary>框長邊小於等於此像素值時視為小缺陷，觸發局部裁切放大。</summary>
    public int SmallBoxMaxSidePx { get; init; } = 256;
}

/// <summary>sam.json 描述的前處理與架構規格。</summary>
public sealed class SamModelSpec
{
    public string Name { get; init; } = "SAM";
    public string License { get; init; } = "";

    /// <summary>架構識別：sam1（MobileSAM／EfficientSAM 單輸出 encoder）或 sam2（SAM 2.1／HQ-SAM 2 三輸出 encoder）。</summary>
    public string Architecture { get; init; } = "sam1";

    /// <summary>true 表示為 SAM 2.1／HQ-SAM 2 三特徵輸出架構。</summary>
    public bool IsSam2 => string.Equals(Architecture, "sam2", StringComparison.OrdinalIgnoreCase);

    public int InputSize { get; init; } = 1024;
    public int MaskSize { get; init; } = 256;

    /// <summary>true：等比例縮放後補在右下（SAM 1／MobileSAM）；false：直接雙線性拉伸成正方形（SAM 2.1／HQ-SAM 2）。</summary>
    public bool KeepAspectRatio { get; init; } = true;

    /// <summary>沒有框時是否在最後補一個標籤 -1 的佔位點。</summary>
    public bool PadWithNotAPoint { get; init; } = true;

    /// <summary>第 0 張是否為單遮罩輸出，其餘為多候選。</summary>
    public bool HasSingleMaskOutput { get; init; } = true;
    public float[] PadColor { get; init; } = [123.675f, 116.28f, 103.53f];

    /// <summary>true：encoder 吃已做 ImageNet 正規化的張量；false：encoder 內部自己正規化，輸入維持 0～255。</summary>
    public bool EncoderExpectsNormalized { get; init; }

    public float[] PixelMean { get; init; } = [123.675f, 116.28f, 103.53f];
    public float[] PixelStd { get; init; } = [58.395f, 57.12f, 57.375f];
}

/// <summary>SAM 推論後端；正式版為 ONNX Runtime。</summary>
public interface ISamBackend : IDisposable
{
    SamModelSpec Spec { get; }

    /// <summary>目前運算裝置的繁體中文狀態。</summary>
    string DeviceStatus { get; }

    /// <summary>輸入為 [1,3,S,S] NCHW RGB（依 Spec 決定 0～255 或 ImageNet 正規化）。</summary>
    IReadOnlyList<SamTensor> Encode(float[] image, CancellationToken ct);

    /// <summary>座標為模型輸入座標；標籤 -1 佔位、0 負點、1 正點、2 框左上、3 框右下。</summary>
    SamDecoderOutput Decode(IReadOnlyList<SamTensor> features, float[] coords, float[] labels, CancellationToken ct);
}

/// <summary>一次 SAM 互動的提示集合，可逐步撤回。</summary>
public sealed class SamPromptSet
{
    private readonly List<SamPoint> _points = [];
    private readonly List<(SamPoint[] Points, MaskRect? Box)> _history = [];

    public IReadOnlyList<SamPoint> Points => _points;
    public MaskRect? Box { get; private set; }
    public bool IsEmpty => _points.Count == 0 && Box is null;
    public bool HasForeground => Box is not null || _points.Any(p => p.Positive);
    public bool CanRemoveLast => _history.Count > 0;

    public void AddPoint(int x, int y, bool positive)
    {
        Remember();
        _points.Add(new SamPoint(x, y, positive));
    }

    /// <summary>設定提示框；已有框時取代舊框，提示點保留。</summary>
    public void SetBox(MaskRect box)
    {
        Remember();
        Box = box;
    }

    public bool RemoveLast()
    {
        if (_history.Count == 0) return false;
        var (points, box) = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        _points.Clear();
        _points.AddRange(points);
        Box = box;
        return true;
    }

    public void Clear()
    {
        _points.Clear();
        _history.Clear();
        Box = null;
    }

    /// <summary>產生給背景執行緒用的不可變快照。</summary>
    public SamPromptSnapshot Snapshot() => new([.. _points], Box);

    private void Remember() => _history.Add(([.. _points], Box));
}

public sealed record SamPromptSnapshot(IReadOnlyList<SamPoint> Points, MaskRect? Box)
{
    public bool HasForeground => Box is not null || Points.Any(p => p.Positive);
}

public sealed record SamCandidate(float[] Logits, float Score);
