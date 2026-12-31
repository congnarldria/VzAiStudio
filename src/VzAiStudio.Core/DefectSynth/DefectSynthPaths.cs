namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 缺陷圖生成的外部模型根目錄。權重、LoRA、venv 一律放在 repo 以外，預設 D:\Models\DefectSynth。
/// 可用環境變數 VZ_DEFECT_SYNTH_ROOT 覆寫，慣例對齊 DETR 的 VZ_DETR_EXTERNAL_ROOT。
/// </summary>
public static class DefectSynthPaths
{
    public const string ExternalRootEnvVarName = "VZ_DEFECT_SYNTH_ROOT";
    public const string DefaultWindowsExternalRoot = @"D:\Models\DefectSynth";
    public const string SyntheticFilePrefix = "synth_";
    public const string DefaultOllamaEndpoint = "http://localhost:11434";
    public const string DefaultOllamaModel = "qwen3-vl:8b-instruct";
    public const string InpaintModelFolderName = "sd15-inpaint";
    public const string LoraFolderName = "lora";
    public const string VenvFolderName = "venv";
    public const string HuggingFaceCacheFolderName = "_hf_cache";

    /// <summary>解析外部根目錄：環境變數優先，否則使用 Windows 預設路徑。</summary>
    public static string ResolveExternalRoot(string? overrideRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRoot))
            return Path.GetFullPath(overrideRoot.Trim());

        var env = Environment.GetEnvironmentVariable(ExternalRootEnvVarName);
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());

        return DefaultWindowsExternalRoot;
    }

    public static string VenvPython(string? root = null) =>
        Path.Combine(ResolveExternalRoot(root), VenvFolderName, "Scripts", "python.exe");

    public static string InpaintModelDir(string? root = null) =>
        Path.Combine(ResolveExternalRoot(root), InpaintModelFolderName);

    public static string LoraDir(string? root = null, string defectKind = "thread") =>
        Path.Combine(ResolveExternalRoot(root), LoraFolderName, defectKind);

    public static string HuggingFaceCacheDir(string? root = null) =>
        Path.Combine(ResolveExternalRoot(root), HuggingFaceCacheFolderName);

    /// <summary>判斷檔名是否為合成圖（前綴 synth_）。</summary>
    public static bool IsSyntheticFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        return Path.GetFileName(fileName).StartsWith(SyntheticFilePrefix, StringComparison.OrdinalIgnoreCase);
    }
}
