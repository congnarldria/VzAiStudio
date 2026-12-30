using System.Runtime.CompilerServices;
using VzAiStudio.Runtime;

namespace VzAiStudio.Tests;

/// <summary>
/// 測試行程啟動時把資料根目錄改到獨立暫存區。
/// 絕不可讓測試讀寫或刪除真實的 %LOCALAPPDATA%\VzAiStudio。
/// </summary>
internal static class StudioTestIsolation
{
    internal static readonly string RealUserHome = StudioAppPaths.DefaultUserHome();
    internal static readonly bool RealUserHomeExistedAtStart = Directory.Exists(RealUserHome);
    internal static readonly string RealModelsRoot = Path.Combine(RealUserHome, "models");
    internal static readonly bool RealModelsExistedAtStart = Directory.Exists(RealModelsRoot);
    internal static readonly DateTime RealUserHomeWriteUtcAtStart =
        RealUserHomeExistedAtStart ? Directory.GetLastWriteTimeUtc(RealUserHome) : DateTime.MinValue;
    internal static readonly string RealLogPath = Path.Combine(RealUserHome, "logs", "studio.log");
    internal static readonly bool RealLogExistedAtStart = File.Exists(RealLogPath);
    internal static readonly DateTime RealLogWriteUtcAtStart =
        RealLogExistedAtStart ? File.GetLastWriteTimeUtc(RealLogPath) : DateTime.MinValue;

    internal static string TestHome { get; private set; } = "";

    [ModuleInitializer]
    internal static void Initialize()
    {
        TestHome = Path.Combine(Path.GetTempPath(), "VzAiStudioTestHome", Environment.ProcessId.ToString(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TestHome);
        Directory.CreateDirectory(Path.Combine(TestHome, "models", "sam"));
        Directory.CreateDirectory(Path.Combine(TestHome, "models", "yolo"));
        Directory.CreateDirectory(Path.Combine(TestHome, "models", "detr"));
        Directory.CreateDirectory(Path.Combine(TestHome, "models", "efficientad"));
        Directory.CreateDirectory(Path.Combine(TestHome, "logs"));
        Environment.SetEnvironmentVariable(StudioAppPaths.HomeEnvVarName, TestHome);
        Environment.SetEnvironmentVariable("VZ_SAM_MODELS_DIR", Path.Combine(TestHome, "models", "sam"));
        Environment.SetEnvironmentVariable("VZ_YOLO_MODELS_DIR", Path.Combine(TestHome, "models", "yolo"));
        Environment.SetEnvironmentVariable("VZ_DETR_MODELS_DIR", Path.Combine(TestHome, "models", "detr"));
        LibTorchCudaPin.EnsureCublasWorkspaceConfig();
        LibTorchCudaPin.PrepareSearchPathAndCublas();
    }
}
