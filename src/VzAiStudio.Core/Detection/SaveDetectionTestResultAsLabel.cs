namespace VzAiStudio.Core.Detection;

/// <summary>把推理結果真實轉寫成標注框。無結果時誠實提示。</summary>
public static class SaveDetectionTestResultAsLabel
{
    public static DetectionOperationResult Convert(IReadOnlyList<DetectionBox>? predicted, out List<DetectionBox> boxes)
    {
        boxes = [];
        if (predicted is null || predicted.Count == 0)
            return DetectionOperationResult.Fail("目前沒有檢測推理結果，無法保存為標注。請先執行推理。");

        foreach (var src in predicted)
        {
            var box = src.Clone();
            box.Id = Guid.NewGuid().ToString("N");
            box.Score = 1;
            boxes.Add(box);
        }

        return DetectionOperationResult.Ok($"已將 {boxes.Count} 個推理框轉寫為標注。");
    }
}
