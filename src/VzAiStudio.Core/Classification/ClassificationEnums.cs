namespace VzAiStudio.Core.Classification;

/// <summary>分類模型架構。</summary>
public enum ClassificationArchitecture
{
    /// <summary>快速模型。</summary>
    Fast = 0,

    /// <summary>高精度模型。</summary>
    HighPrecision = 1,

    /// <summary>精細分類：高解析局部細節＋多尺度注意力池化。</summary>
    FineGrained = 2
}

/// <summary>分類標注狀態。</summary>
public enum ClassificationImageStatus
{
    Unlabeled = 0,
    Labeled = 1
}
