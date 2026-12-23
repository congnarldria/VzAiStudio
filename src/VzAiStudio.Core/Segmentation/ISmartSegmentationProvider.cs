namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 智能標注提供者介面。第 6 階段使用純影像演算法；第 7／8 階段訓練完成後可替換成模型輔助提案。
/// </summary>
public interface ISmartSegmentationProvider
{
    /// <summary>提供者說明，供 UI 誠實顯示目前是否依賴訓練模型。</summary>
    string Description { get; }

    /// <summary>是否依賴已訓練模型。第 6 階段必須為 false。</summary>
    bool RequiresTrainedModel { get; }

    /// <summary>
    /// 依前景／背景筆劃產生預覽遮罩。不得修改輸入影像。
    /// </summary>
    SmartSegmentationPreview Preview(
        RgbImageBuffer image,
        IReadOnlyList<SmartAnnotationStroke> strokes,
        bool fillHoles,
        bool smooth,
        MaskRect? roi = null);
}
