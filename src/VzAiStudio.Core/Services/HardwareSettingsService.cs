using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 硬體選擇持久化。優先寫入工作區設定，沒有工作區時寫入使用者設定目錄。
/// </summary>
public sealed class HardwareSettingsService
{
    public const string FileName = "hardware-settings.json";
    private readonly string _userSettingsDirectory;

    public HardwareSettingsService(string userSettingsDirectory)
    {
        _userSettingsDirectory = userSettingsDirectory;
        Directory.CreateDirectory(_userSettingsDirectory);
    }

    public HardwareSettingsDocument Load(string? workspaceRoot)
    {
        foreach (var path in CandidatePaths(workspaceRoot))
        {
            if (!File.Exists(path))
                continue;
            try
            {
                var doc = JsonFileStore.Read<HardwareSettingsDocument>(path, "硬體設定");
                doc.Clamp();
                HardwareRuntime.Apply(doc);
                return doc;
            }
            catch
            {
                // 壞檔時改讀下一候選路徑。
            }
        }

        var created = HardwareSettingsDocument.CreateDefault();
        HardwareRuntime.Apply(created);
        return created;
    }

    public void Save(string? workspaceRoot, HardwareSettingsDocument settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();
        settings.Format = "vzhw";
        JsonFileStore.Write(UserPath, settings);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            JsonFileStore.Write(WorkspacePath(workspaceRoot), settings);
        HardwareRuntime.Apply(settings);
    }

    public string DescribeProbe(NativeDeviceProbe probe)
    {
        if (!probe.DllLoaded)
            return string.IsNullOrWhiteSpace(probe.Message) ? "尚未載入 VzAiStudio.Native.dll。" : probe.Message;
        if (!probe.HasLibTorch)
            return "已載入原生 DLL，但未連結 LibTorch。無顯卡時請改用 CPU-only LibTorch 建置。";
        if (probe.CudaAvailable && probe.DeviceCount > 0)
            return string.IsNullOrWhiteSpace(probe.DeviceName)
                ? $"已偵測到 {probe.DeviceCount} 張 CUDA 顯卡。"
                : probe.DeviceName;
        return "未偵測到可用 NVIDIA 顯卡，將自動改用 CPU（FP32）執行";
    }

    private IEnumerable<string> CandidatePaths(string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            yield return WorkspacePath(workspaceRoot);
        yield return UserPath;
    }

    private string UserPath => Path.Combine(_userSettingsDirectory, FileName);

    private static string WorkspacePath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, FileName);
}
