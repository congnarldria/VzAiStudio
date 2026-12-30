using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>偏好設定與視窗開關的讀寫。</summary>
public sealed class StudioPreferencesService
{
    public const string PreferencesFileName = "preferences.json";
    public const string WindowLayoutFileName = "window-layout.json";

    private readonly string _directory;

    public StudioPreferencesService(string userSettingsDirectory)
    {
        _directory = userSettingsDirectory;
        Directory.CreateDirectory(_directory);
    }

    public StudioPreferencesDocument LoadPreferences()
    {
        var path = Path.Combine(_directory, PreferencesFileName);
        if (!File.Exists(path))
        {
            VzAiStudio.Core.ExternalData.LicenseExportPolicy.Apply(false, null, null);
            return new StudioPreferencesDocument();
        }
        try
        {
            var doc = JsonFileStore.Read<StudioPreferencesDocument>(path, "偏好設定");
            doc.Clamp();
            VzAiStudio.Core.ExternalData.LicenseExportPolicy.Apply(
                doc.AllowUnrecordedWeightsForReleaseExport,
                doc.AllowUnrecordedWeightsEnabledUtc,
                doc.AllowUnrecordedWeightsNote);
            return doc;
        }
        catch
        {
            VzAiStudio.Core.ExternalData.LicenseExportPolicy.ResetForTests();
            return new StudioPreferencesDocument();
        }
    }

    public void SavePreferences(StudioPreferencesDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.Clamp();
        JsonFileStore.Write(Path.Combine(_directory, PreferencesFileName), document);
        VzAiStudio.Core.ExternalData.LicenseExportPolicy.Apply(
            document.AllowUnrecordedWeightsForReleaseExport,
            document.AllowUnrecordedWeightsEnabledUtc,
            document.AllowUnrecordedWeightsNote);
    }

    public WindowLayoutSettingsDocument LoadWindowLayout()
    {
        var path = Path.Combine(_directory, WindowLayoutFileName);
        if (!File.Exists(path))
            return new WindowLayoutSettingsDocument();
        try
        {
            return JsonFileStore.Read<WindowLayoutSettingsDocument>(path, "視窗開關");
        }
        catch
        {
            return new WindowLayoutSettingsDocument();
        }
    }

    public void SaveWindowLayout(WindowLayoutSettingsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JsonFileStore.Write(Path.Combine(_directory, WindowLayoutFileName), document);
    }
}
