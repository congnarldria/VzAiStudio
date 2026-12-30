using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Pipeline;

// 這些型別獨立成檔，供 VzAiStudio.Runtime 以同一份原始碼編入產線 SDK。

/// <summary>上游遮罩中的一個連通區。</summary>
public sealed class MaskComponent
{
    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>連通區序號。</summary>
    public int Index { get; set; }

    /// <summary>像素面積。</summary>
    public int Area { get; set; }

    /// <summary>軸對齊最小 X。</summary>
    public int MinX { get; set; }

    /// <summary>軸對齊最小 Y。</summary>
    public int MinY { get; set; }

    /// <summary>軸對齊最大 X（含）。</summary>
    public int MaxX { get; set; }

    /// <summary>軸對齊最大 Y（含）。</summary>
    public int MaxY { get; set; }

    /// <summary>連通區像素（原圖座標）。</summary>
    public List<CropPoint> Pixels { get; set; } = new();
}

/// <summary>裁切幾何使用的點。</summary>
public readonly record struct CropPoint(double X, double Y);
