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
    public bool ShowAutoSaveVersionHint { get; set; } = true;
    public string DefaultWorkspaceFolder { get; set; } = "";
    public string DefaultProjectFolder { get; set; } = "";
    public string LogLevel { get; set; } = "資訊";

    /// <summary>
    /// 分割標注筆／遮罩疊加的預設填色不透明度（0.0～1.0）。
    /// 舊版設定檔沒有這個欄位時，會採用預設的標準半透明 0.45。
    /// </summary>
    public double AnnotationFillOpacity { get; set; } = Segmentation.AnnotationOverlayComposer.DefaultFillOpacity;

    /// <summary>主圖庫檢視模式：「詳細」或「小圖」。舊設定檔沒有此欄位時預設小圖。</summary>
    public string GalleryViewMode { get; set; } = Gallery.GalleryViewSettings.CompactMode;

    /// <summary>小圖模式縮圖解碼寬度。允許 96、128、160、192。</summary>
    public int GalleryThumbnailDecodeWidth { get; set; } = 128;

    /// <summary>分割標注工作區影像清單模式：「縮圖」或「詳細」。預設縮圖，選擇會記住。</summary>
    public string SegmentationImageListMode { get; set; } = Gallery.GalleryViewSettings.ThumbnailMode;

    public void Clamp()
    {
        if (string.IsNullOrWhiteSpace(ThemeName))
            ThemeName = "深色工業";
        if (string.IsNullOrWhiteSpace(LogLevel))
            LogLevel = "資訊";
        DefaultWorkspaceFolder ??= "";
        DefaultProjectFolder ??= "";
        AnnotationFillOpacity = Segmentation.AnnotationOverlayComposer.ClampOpacity(AnnotationFillOpacity);
        GalleryViewMode = Gallery.GalleryViewSettings.NormalizeMode(GalleryViewMode);
        GalleryThumbnailDecodeWidth = Gallery.GalleryViewSettings.NormalizeDecodeWidth(GalleryThumbnailDecodeWidth);
        SegmentationImageListMode = Gallery.GalleryViewSettings.NormalizeSegmentationListMode(SegmentationImageListMode);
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
