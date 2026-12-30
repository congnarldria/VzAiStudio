namespace VzAiStudio.Core.Viewing;

// 這些型別獨立成檔，供 VzAiStudio.Runtime 以同一份原始碼編入產線 SDK。

/// <summary>分割自動切分預設組態，供第 7 階段訓練與推理直接呼叫。</summary>
public sealed class AutoSplitSettings
{
    public bool Enabled { get; set; }
    public double TileWidth { get; set; } = 512;
    public double TileHeight { get; set; } = 512;
    public double Overlap { get; set; }
    public AutoSplitOverlapUnit OverlapUnit { get; set; } = AutoSplitOverlapUnit.Pixel;
    public AutoSplitBoundaryMode BoundaryMode { get; set; } = AutoSplitBoundaryMode.ShiftIn;
    public bool SkipFullyMasked { get; set; }

    public AutoSplitSettings Clone() => new()
    {
        Enabled = Enabled,
        TileWidth = TileWidth,
        TileHeight = TileHeight,
        Overlap = Overlap,
        OverlapUnit = OverlapUnit,
        BoundaryMode = BoundaryMode,
        SkipFullyMasked = SkipFullyMasked
    };
}

/// <summary>自動切分預覽摘要。</summary>
public sealed class AutoSplitPreview
{
    public int TileCount { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public double OverlapXPx { get; init; }
    public double OverlapYPx { get; init; }
    public string BoundaryDescription { get; init; } = "";
    public string SummaryText { get; init; } = "";
    public IReadOnlyList<AutoSplitTile> Tiles { get; init; } = Array.Empty<AutoSplitTile>();
}

/// <summary>單一自動切分切塊。</summary>
public sealed class AutoSplitTile
{
    public int Row { get; init; }
    public int Col { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double PadRight { get; init; }
    public double PadBottom { get; init; }
}
