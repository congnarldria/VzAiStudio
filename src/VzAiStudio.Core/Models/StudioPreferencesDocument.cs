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

    public void Clamp()
    {
        if (string.IsNullOrWhiteSpace(ThemeName))
            ThemeName = "深色工業";
        if (string.IsNullOrWhiteSpace(LogLevel))
            LogLevel = "資訊";
        DefaultWorkspaceFolder ??= "";
        DefaultProjectFolder ??= "";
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
