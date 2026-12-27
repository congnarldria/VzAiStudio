using System.Text.Json;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 真實螺絲端到端實測抓到的回歸測試：
/// 1. 原生訓練回傳無號隨機 seed 大於 Int32.MaxValue 時，檢測／分類存檔不再拋出 FormatException。
/// 2. 定位推理優先讀取訓練產生的 model-meta.json（架構、角度/尺寸預測旗標、類別數與輸入尺寸），
///    不再因呼叫端傳入預設 LocationTrainConfig 而覆寫成錯誤維度或關閉角度預測。
/// 3. 模型匯出排除檢測／分類／定位三模組的 predictions 快取與 train-cache。
/// </summary>
public sealed class RealPipelineBugfixRegressionTests
{
    [Fact]
    public void ReadSeedOrDefault_HandlesUnsignedRandomSeedsAboveInt32MaxValue()
    {
        using var d1 = JsonDocument.Parse("{\"seed\": 3000000000}");
        int s1 = DetectionTrainingService.ReadSeedOrDefault(d1.RootElement, 0);
        Assert.Equal(unchecked((int)3000000000u), s1);

        using var d2 = JsonDocument.Parse("{\"seed\": 4294967295}");
        int s2 = DetectionTrainingService.ReadSeedOrDefault(d2.RootElement, 0);
        Assert.Equal(-1, s2);

        using var d3 = JsonDocument.Parse("{\"seed\": 42}");
        Assert.Equal(42, DetectionTrainingService.ReadSeedOrDefault(d3.RootElement, 7));

        using var d4 = JsonDocument.Parse("{}");
        Assert.Equal(7, DetectionTrainingService.ReadSeedOrDefault(d4.RootElement, 7));
    }

    [Fact]
    public void LocationBuildInferConfigJson_PrefersPersistedModelMetaOverDefaultTrainConfig()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var proj = tmp.Session.CreateProject("定位中繼資料驗證");
        const string nodeId = "locnode01";
        var nodeDir = LocationTrainingService.NodeDir(proj.RootPath, nodeId);
        Directory.CreateDirectory(nodeDir);

        File.WriteAllText(
            Path.Combine(nodeDir, StudioFormat.ModelMetaFileName),
            "{\"format\":\"vzmodel\",\"architecture\":\"HighPrecision\",\"predictAngle\":true,\"predictSize\":true,\"numClasses\":3,\"inputWidth\":256,\"inputHeight\":256,\"weightsFile\":\"model.vzloc.pt\"}");

        var device = new ComputeDeviceDecision { Success = true, Resolved = ComputeDeviceMode.Cpu, CpuThreads = 4 };
        // 模擬 OneClickInferenceService 與 SdkFlowPipeline 傳入預設 LocationTrainConfig()
        var json = LocationTrainingService.BuildInferConfigJson(
            proj.RootPath, nodeId, new LocationTrainConfig(), new LocationInferConfig { ConfidenceThreshold = 0.25 }, device);

        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal("HighPrecision", root.GetProperty("architecture").GetString());
        Assert.True(root.GetProperty("predictAngle").GetBoolean());
        Assert.True(root.GetProperty("predictSize").GetBoolean());
        Assert.Equal(3, root.GetProperty("numClasses").GetInt32());
        Assert.Equal(256, root.GetProperty("inputWidth").GetInt32());
        Assert.Equal(256, root.GetProperty("inputHeight").GetInt32());
        Assert.Equal("cpu", root.GetProperty("deviceMode").GetString());
    }

    [Fact]
    public void LocationBuildInferConfigJson_FallsBackToTrainConfigWhenModelMetaMissing()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var proj = tmp.Session.CreateProject("定位缺中繼資料相容");
        const string nodeId = "locnode02";

        var train = new LocationTrainConfig
        {
            NetworkKind = LocationNetworkKind.HighPrecision,
            PredictAngle = true,
            PredictSize = false
        };
        var device = new ComputeDeviceDecision { Success = true, Resolved = ComputeDeviceMode.Cpu, CpuThreads = 2 };
        var json = LocationTrainingService.BuildInferConfigJson(
            proj.RootPath, nodeId, train, new LocationInferConfig(), device);

        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        Assert.Equal("HighPrecision", root.GetProperty("architecture").GetString());
        Assert.True(root.GetProperty("predictAngle").GetBoolean());
        Assert.False(root.GetProperty("predictSize").GetBoolean());
        Assert.Equal(8, root.GetProperty("numClasses").GetInt32());
        Assert.Equal(128, root.GetProperty("inputWidth").GetInt32());
        Assert.Equal(128, root.GetProperty("inputHeight").GetInt32());
    }

    [Fact]
    public void ModelExport_ExcludesPredictionCachesForDetectionClassificationAndLocation()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var proj = tmp.Session.CreateProject("匯出排除快取驗證");
        var exporter = new ModelExportService();

        var cases = new[]
        {
            ("det01", "detection", StudioFormat.DetectionWeightsFileName, "img1" + StudioFormat.DetectionPredictionSuffix),
            ("cls01", "classify", StudioFormat.ClassificationWeightsFileName, "img1" + StudioFormat.ClassificationPredictionSuffix),
            ("loc01", "location", StudioFormat.LocationWeightsFileName, "img1" + StudioFormat.LocationPredictionSuffix)
        };

        foreach (var (nodeId, typeId, weightsFile, predFile) in cases)
        {
            var nodeDir = Path.Combine(proj.RootPath, StudioFormat.ModelsFolderName, nodeId);
            Directory.CreateDirectory(Path.Combine(nodeDir, StudioFormat.PredictionsFolderName));
            Directory.CreateDirectory(Path.Combine(nodeDir, "train-cache"));
            File.WriteAllText(Path.Combine(nodeDir, weightsFile), "weights");
            File.WriteAllText(Path.Combine(nodeDir, StudioFormat.ModelMetaFileName), "{}");
            File.WriteAllText(Path.Combine(nodeDir, StudioFormat.PredictionsFolderName, predFile), "{}");
            File.WriteAllText(Path.Combine(nodeDir, "train-cache", "0.rgb"), "tmp");

            var outDir = Path.Combine(tmp.Root, "out_" + nodeId);
            exporter.Export(proj, nodeId, typeId, typeId, outDir);
            var files = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(outDir, f).Replace('\\', '/'))
                .ToList();

            Assert.Contains(weightsFile, files);
            Assert.Contains(StudioFormat.ModelMetaFileName, files);
            Assert.DoesNotContain(files, f => f.StartsWith("predictions/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, f => f.StartsWith("train-cache/", StringComparison.OrdinalIgnoreCase));
        }
    }
}
