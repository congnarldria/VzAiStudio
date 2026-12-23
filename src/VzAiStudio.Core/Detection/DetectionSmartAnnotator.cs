using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Detection;

/// <summary>
/// 純 C# 互動式檢測智能標注。沿用第 6 階段邊界感知演算法產生候選外接框。
/// 誠實標示為純影像演算法提案，不依賴訓練模型。
/// </summary>
public static class DetectionSmartAnnotator
{
    public const string AlgorithmDescription =
        "目前為純影像演算法智能標注（不依賴訓練模型）。沿用第 6 階段邊界感知分割產生候選外接框，可點前景／背景修正。";

    public static DetectionSmartProposal Propose(
        RgbImageBuffer image,
        IReadOnlyList<SmartAnnotationStroke> strokes,
        byte classId,
        bool fillHoles = true,
        bool smooth = true)
    {
        ArgumentNullException.ThrowIfNull(image);
        var engine = new SmartSegmentationEngine();
        var preview = engine.Preview(image, strokes, fillHoles, smooth);
        if (!preview.Success)
        {
            return new DetectionSmartProposal
            {
                Success = false,
                Message = preview.Message,
                Width = image.Width,
                Height = image.Height,
                Mask = preview.Mask
            };
        }

        int minX = image.Width, minY = image.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                if (preview.Mask[y * image.Width + x] == 0)
                    continue;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < 0)
        {
            return new DetectionSmartProposal
            {
                Success = false,
                Message = "智能標注沒有產生有效前景，無法形成外接框。",
                Width = image.Width,
                Height = image.Height,
                Mask = preview.Mask
            };
        }

        var box = new DetectionBox
        {
            ClassId = classId,
            X = minX,
            Y = minY,
            Width = Math.Max(1, maxX - minX + 1),
            Height = Math.Max(1, maxY - minY + 1),
            Score = 1
        };
        return new DetectionSmartProposal
        {
            Success = true,
            Message = AlgorithmDescription + $" 已產生候選外接框 {box.Width:0}×{box.Height:0}。",
            Box = box,
            Mask = preview.Mask,
            Width = image.Width,
            Height = image.Height
        };
    }
}
