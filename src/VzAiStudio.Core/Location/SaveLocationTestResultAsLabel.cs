using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Location;

/// <summary>定位「保存測試結果為標注」的轉換結果。</summary>
public sealed class LocationTestResultWriteBack
{
    /// <summary>是否可以寫回。</summary>
    public bool Success { get; init; }

    /// <summary>繁體中文說明。</summary>
    public string Message { get; init; } = "";

    /// <summary>轉換後的標注關鍵點（含旋轉框的寬、高、角度）。</summary>
    public List<LocationPoint> Points { get; init; } = new();
}

/// <summary>
/// 定位「保存測試結果為標注」：把目前影像的推理快取真實轉寫成標注關鍵點。
/// 沒有推理快取時誠實拒絕，不會產生任何假資料。
/// </summary>
public static class SaveLocationTestResultAsLabel
{
    public const string NoResultMessage = "目前影像尚無定位測試結果，請先在「訓練／測試／評估」視窗對這張影像執行推理，再保存測試結果為標注。";

    /// <summary>
    /// 轉換推理快取。cache 為 null 代表目前影像沒有測試結果。
    /// 推理成功但沒有任何關鍵點時仍視為有效結果，寫回 0 筆。
    /// </summary>
    public static LocationTestResultWriteBack Convert(LocationPredictionCache? cache, int imageWidth, int imageHeight)
    {
        if (cache is null)
            return new LocationTestResultWriteBack { Success = false, Message = NoResultMessage };

        var points = new List<LocationPoint>();
        foreach (var src in cache.RawPoints ?? [])
        {
            var p = src.Clone();
            p.Id = Guid.NewGuid().ToString("N");
            if (p.Width <= 0) p.Width = 8;
            if (p.Height <= 0) p.Height = p.Width;
            p.ClampTo(Math.Max(1, imageWidth), Math.Max(1, imageHeight));
            points.Add(p);
        }

        int rotated = points.Count(p => Math.Abs(p.AngleDeg) > 1e-6 || Math.Abs(p.Width - p.Height) > 1e-6);
        string detail = rotated > 0 ? $"（其中 {rotated} 筆含旋轉框的寬高或角度）" : "";
        return new LocationTestResultWriteBack
        {
            Success = true,
            Points = points,
            Message = $"已將 {points.Count} 筆測試結果關鍵點寫回目前影像的標注並保存{detail}。"
        };
    }

    /// <summary>從磁碟讀取目前影像的推理快取並轉換；沒有快取時回傳失敗結果。</summary>
    public static LocationTestResultWriteBack ConvertFromDisk(LocationTrainingService training, string projectRoot, string nodeId, string imageId, int imageWidth, int imageHeight)
    {
        var cache = training.TryLoadPrediction(projectRoot, nodeId, imageId);
        return Convert(cache, imageWidth, imageHeight);
    }
}
