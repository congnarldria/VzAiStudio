using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.Templates;

/// <summary>工程 warmup.json 讀寫。沒有檔案時使用程式預設預熱參數。</summary>
public static class ProjectWarmupStore
{
    public static string PathFor(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.WarmupFileName);

    public static FlowTemplateWarmupSettings LoadOrDefault(string projectRoot)
    {
        var path = PathFor(projectRoot);
        if (!File.Exists(path))
            return new FlowTemplateWarmupSettings();
        try
        {
            var settings = JsonFileStore.Read<FlowTemplateWarmupSettings>(path, "預熱設定");
            settings.Clamp();
            return settings;
        }
        catch
        {
            return new FlowTemplateWarmupSettings();
        }
    }

    public static void Save(string projectRoot, FlowTemplateWarmupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();
        JsonFileStore.Write(PathFor(projectRoot), settings);
    }

    public static VzWarmupOptions LoadOptions(string projectRoot) =>
        LoadOrDefault(projectRoot).ToOptions();
}
