using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Models;

/// <summary>
/// 使用者偏好設定。存在使用者設定目錄，不綁單一專案。
/// </summary>
public sealed class StudioPreferencesDocument
{
    public string Format { get; set; } = "vzpref";
    public int FormatVersion { get; set; } = 1;
    public string ThemeName { get; set; } = "深色工業";
    public ComputeDeviceMode DefaultDeviceMode { get; set; } = ComputeDeviceMode.Auto;

    /// <summary>CPU 執行緒模式：auto（實體核心÷CPU 模型數）或 fixed（固定 N）。預設 auto。</summary>
    public string CpuThreadMode { get; set; } = "auto";

    /// <summary>固定模式下的 CPU 執行緒數。自動模式忽略此值。</summary>
    public int CpuThreads { get; set; }
    public bool ShowAutoSaveVersionHint { get; set; } = true;
    public string DefaultWorkspaceFolder { get; set; } = "";
    public string DefaultProjectFolder { get; set; } = "";
    public string LogLevel { get; set; } = "資訊";

    /// <summary>主視窗下方「即時記錄」面板是否開啟。舊設定檔沒有此欄位時預設關閉。</summary>
    public bool ShowLiveLogPanel { get; set; }

    /// <summary>即時記錄面板高度（像素）。舊設定檔沒有此欄位或值無效時使用 200。</summary>
    public double LiveLogPanelHeight { get; set; } = StudioLogLiveLimits.DefaultPanelHeight;

    /// <summary>
    /// 是否把訓練／推論的詳細 batch 進度寫入 studio.log。
    /// 舊設定檔沒有此欄位時預設開啟；關閉後仍會記錄每輪結束、停止、失敗與 CPU 回退。
    /// </summary>
    public bool LogDetailedBatchProgress { get; set; } = true;

    /// <summary>
    /// 分割標注筆／遮罩疊加的預設填色不透明度（0.0～1.0）。
    /// 舊版設定檔沒有這個欄位時，會採用預設的標準半透明 0.45。
    /// </summary>
    public double AnnotationFillOpacity { get; set; } = Segmentation.AnnotationOverlayComposer.DefaultFillOpacity;

    /// <summary>
    /// 文字／數字欄取得焦點時是否自動彈出螢幕鍵盤。舊設定檔沒有此欄時預設開啟。
    /// </summary>
    public bool OnScreenKeyboardAutoShow { get; set; } = true;

    /// <summary>
    /// 螢幕鍵盤預設輸入模式：「中文」或「英文」。舊設定檔沒有此欄時預設中文（注音）。
    /// </summary>
    public string OnScreenKeyboardDefaultLanguage { get; set; } = Keyboard.OnScreenKeyboardLanguages.Chinese;

    /// <summary>
    /// 分割標注工作區上方工具區高度（像素）。
    /// 0 或舊版設定檔沒有這個欄位時，開啟工作區會使用預設高度。
    /// </summary>
    public double SegmentationToolbarHeight { get; set; }

    /// <summary>
    /// 上次使用的分割標注筆刷大小（px）。預設為「中 25 px」；舊檔存 0 時改用預設值。
    /// 舊的四檔值（15、30、60）會原樣保留，畫面上顯示為「自訂 N px」。
    /// </summary>
    public int SegmentationBrushSize { get; set; } = Segmentation.BrushSizePresets.DefaultSize;

    /// <summary>
    /// 是否允許把沒有授權紀錄的外部權重用於正式匯出。預設 false（保守）。
    /// 仁杰尚未決定最終政策前，必須由使用者在偏好設定明確開啟。
    /// </summary>
    public bool AllowUnrecordedWeightsForReleaseExport { get; set; }

    /// <summary>使用者開啟上述選項的時間；關閉時為 null。</summary>
    public DateTimeOffset? AllowUnrecordedWeightsEnabledUtc { get; set; }

    /// <summary>開啟未記錄權重正式匯出時寫入的說明。</summary>
    public string AllowUnrecordedWeightsNote { get; set; } = "";
    /// <summary>圖庫檢視模式：「詳細」或「小圖」。舊設定檔沒有此欄位時維持詳細模式。</summary>
    public string GalleryViewMode { get; set; } = VzAiStudio.Core.Gallery.GalleryViewSettings.CompactMode;

    /// <summary>小圖模式縮圖解碼寬度。允許 96、128、160、192。</summary>
    public int GalleryThumbnailDecodeWidth { get; set; } = 128;

    /// <summary>分割標注工作區影像清單模式：「縮圖」或「詳細」。預設縮圖，選擇會記住。</summary>
    public string SegmentationImageListMode { get; set; } = Gallery.GalleryViewSettings.ThumbnailMode;

    /// <summary>是否在開專案與匯入後，把影像預先解碼進記憶體。關閉後改回換圖時預讀。</summary>
    public bool ImageMemoryCacheEnabled { get; set; } = true;

    /// <summary>
    /// 影像記憶體快取上限（MB）。0 表示自動，使用可用實體記憶體的 50%。
    /// 實際載入時仍不會超過可用 RAM 的 50%。
    /// </summary>
    public int ImageMemoryCacheLimitMb { get; set; }

    /// <summary>X-AnyLabeling 執行檔路徑。空白表示匯出後只開啟交換資料夾。</summary>
    public string XAnyLabelingExecutablePath { get; set; } = "";

    /// <summary>ISAT 執行檔路徑。空白表示匯出後只開啟交換資料夾。</summary>
    public string IsatExecutablePath { get; set; } = "";

    public void Clamp()
    {
        if (string.IsNullOrWhiteSpace(ThemeName))
            ThemeName = "深色工業";
        if (string.IsNullOrWhiteSpace(LogLevel))
            LogLevel = "資訊";
        DefaultWorkspaceFolder ??= "";
        DefaultProjectFolder ??= "";
        XAnyLabelingExecutablePath ??= "";
        IsatExecutablePath ??= "";
        CpuThreadMode = string.Equals(CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) ? "fixed" : "auto";
        CpuThreads = CpuThreads < 0 ? 0 : Math.Min(CpuThreads, 256);
        AnnotationFillOpacity = Segmentation.AnnotationOverlayComposer.ClampOpacity(AnnotationFillOpacity);
        OnScreenKeyboardDefaultLanguage = Keyboard.OnScreenKeyboardLanguages.Normalize(OnScreenKeyboardDefaultLanguage);
        SegmentationToolbarHeight = Segmentation.SegmentationToolbarLayout.ClampStored(SegmentationToolbarHeight);
        SegmentationBrushSize = Segmentation.BrushSizePresets.ResolveRemembered(SegmentationBrushSize);
        AllowUnrecordedWeightsNote ??= "";
        if (!AllowUnrecordedWeightsForReleaseExport)
        {
            AllowUnrecordedWeightsEnabledUtc = null;
            AllowUnrecordedWeightsNote = "";
        }
        else if (AllowUnrecordedWeightsEnabledUtc is null)
        {
            AllowUnrecordedWeightsEnabledUtc = DateTimeOffset.UtcNow;
            if (string.IsNullOrWhiteSpace(AllowUnrecordedWeightsNote))
                AllowUnrecordedWeightsNote = "使用者在偏好設定明確允許未記錄授權的外部權重用於正式匯出。";
        }
        LiveLogPanelHeight = StudioLogLiveLimits.ClampPanelHeight(LiveLogPanelHeight);
        GalleryViewMode = VzAiStudio.Core.Gallery.GalleryViewSettings.NormalizeMode(GalleryViewMode);
        GalleryThumbnailDecodeWidth = VzAiStudio.Core.Gallery.GalleryViewSettings.NormalizeDecodeWidth(GalleryThumbnailDecodeWidth);
        SegmentationImageListMode = Gallery.GalleryViewSettings.NormalizeSegmentationListMode(SegmentationImageListMode);
        if (ImageMemoryCacheLimitMb < 0)
            ImageMemoryCacheLimitMb = 0;
    }
}

/// <summary>
/// 主畫布／屬性面板視窗開關。存檔後下次啟動還原。
/// </summary>
public sealed class WindowLayoutSettingsDocument
{
    public string Format { get; set; } = "vzwin";
    public int FormatVersion { get; set; } = 1;
    public bool ShowCrosshair { get; set; } = true;
    public bool ShowCoordinates { get; set; } = true;
    public bool ShowRulers { get; set; } = true;
    public bool ShowGuideLines { get; set; }
    public bool ShowImageInfoBar { get; set; } = true;
    public bool ShowOkNgBadge { get; set; } = true;
    public bool ShowAdvancedParameters { get; set; }
}
